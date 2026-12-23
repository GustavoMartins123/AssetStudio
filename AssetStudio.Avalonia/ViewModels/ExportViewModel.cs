using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum ExportOperationMode
    {
        None = 0,
        Convert = 1,
        Raw = 2,
        Dump = 3,
        SplitObjects = 4,
        Animator = 5,
        ExtractBundle = 6,
        XmlList = 7,
    }

    public enum ExportOperationStatus
    {
        Idle = 0,
        Running = 1,
        Cancelling = 2,
        Completed = 3,
        Cancelled = 4,
        Failed = 5,
    }

    public sealed class ExportViewModel : ViewModelBase, IExportProgressReporter, IDisposable
    {
        public const int DefaultProgressThrottleMs = 50;

        private readonly Action<Action> _dispatchToUi;
        private readonly int _progressThrottleMs;
        private readonly Func<long> _clockTicksProvider;
        private readonly object _lifecycleLock = new();
        private readonly object _timerLock = new();

        private CancellationTokenSource? _activeCts;
        private Timer? _trailingFlushTimer;
        private PendingProgressPayload? _pendingProgressPayload;
        private PendingStagePayload? _pendingStagePayload;
        private PendingStatusPayload? _pendingStatusPayload;
        private int _progressFlushQueued;
        private int _stageFlushQueued;
        private int _statusFlushQueued;
        private long _lastStageDispatchTicks;
        private long _lastStatusDispatchTicks;
        private int _snapshotBatchDepth;
        private long _operationGeneration;
        private long _activeOperationGeneration;
        private int _isBusyFlag;
        private int _isExportingFlag;
        private int _isExtractingFlag;
        private int _currentTotalCount;
        private int _lastReportedPercent = -1;
        private long _lastProgressDispatchTicks;
        private int _progressDispatchCount;
        private int _uiMaxCompletedCount;
        private ExportOperationMode _lastStartedMode = ExportOperationMode.None;
        private bool _disposed;

        public event Action? SnapshotApplied;

        internal bool IsApplyingSnapshot => _snapshotBatchDepth > 0;

        private sealed record PendingProgressPayload(
            long Generation,
            int EffectiveTotal,
            int SafeCompleted,
            int Percent,
            int SafeSucceeded,
            int SafeSkipped,
            int SafeFailed,
            string SafeItem,
            bool Force);

        private sealed record PendingStagePayload(
            long Generation,
            int ClampedPercent,
            bool HasStatus,
            string CleanText);

        private sealed record PendingStatusPayload(
            long Generation,
            string CleanText);

        private bool _isExporting;
        private bool _isExtracting;
        private bool _isBusy;
        private bool _canCancel;
        private bool _isCancellationRequested;
        private int _progressPercent;
        private int _completedCount;
        private int _totalCount;
        private int _succeededCount;
        private int _skippedCount;
        private int _failedCount;
        private string _currentItemName = string.Empty;
        private string _statusText = string.Empty;
        private string _lastExportFolder = string.Empty;
        private string? _lastErrorLogPath;
        private ExportOperationMode _activeMode = ExportOperationMode.None;
        private ExportOperationStatus _status = ExportOperationStatus.Idle;

        public ExportViewModel(
            Action<Action>? dispatchToUi = null,
            int progressThrottleMs = DefaultProgressThrottleMs,
            Func<long>? clockTicksProvider = null)
        {
            _dispatchToUi = dispatchToUi ?? (static action => action());
            _progressThrottleMs = Math.Max(0, progressThrottleMs);
            _clockTicksProvider = clockTicksProvider ?? (static () => Environment.TickCount64);
            var initialTicks = _clockTicksProvider() - _progressThrottleMs - 1;
            _lastProgressDispatchTicks = initialTicks;
            _lastStageDispatchTicks = initialTicks;
            _lastStatusDispatchTicks = initialTicks;
        }

        public bool IsExporting
        {
            get => Volatile.Read(ref _isExportingFlag) != 0;
            private set => SetProperty(ref _isExporting, value);
        }

        public bool IsExtracting
        {
            get => Volatile.Read(ref _isExtractingFlag) != 0;
            private set => SetProperty(ref _isExtracting, value);
        }

        public bool IsBusy
        {
            get => Volatile.Read(ref _isBusyFlag) != 0;
            private set => SetProperty(ref _isBusy, value);
        }

        public bool CanCancel
        {
            get => _canCancel;
            private set => SetProperty(ref _canCancel, value);
        }

        public bool IsCancellationRequested
        {
            get => _isCancellationRequested;
            private set => SetProperty(ref _isCancellationRequested, value);
        }

        public int ProgressPercent
        {
            get => _progressPercent;
            private set
            {
                if (SetProperty(ref _progressPercent, value))
                {
                    OnPropertyChanged(nameof(FormattedPercentText));
                }
            }
        }

        public string FormattedPercentText => $"{_progressPercent}%";

        public int CompletedCount
        {
            get => _completedCount;
            private set => SetProperty(ref _completedCount, value);
        }

        public int TotalCount
        {
            get => _totalCount;
            private set => SetProperty(ref _totalCount, value);
        }

        public int SucceededCount
        {
            get => _succeededCount;
            private set => SetProperty(ref _succeededCount, value);
        }

        public int SkippedCount
        {
            get => _skippedCount;
            private set => SetProperty(ref _skippedCount, value);
        }

        public int FailedCount
        {
            get => _failedCount;
            private set => SetProperty(ref _failedCount, value);
        }

        public string CurrentItemName
        {
            get => _currentItemName;
            private set => SetProperty(ref _currentItemName, value ?? string.Empty);
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value ?? string.Empty);
        }

        public string LastExportFolder
        {
            get => _lastExportFolder;
            private set => SetProperty(ref _lastExportFolder, value ?? string.Empty);
        }

        public string? LastErrorLogPath
        {
            get => _lastErrorLogPath;
            private set => SetProperty(ref _lastErrorLogPath, string.IsNullOrWhiteSpace(value) ? null : value);
        }

        public ExportOperationMode ActiveMode
        {
            get => _activeMode;
            private set => SetProperty(ref _activeMode, value);
        }

        public ExportOperationStatus Status
        {
            get => _status;
            private set => SetProperty(ref _status, value);
        }

        public int ProgressDispatchCount => Volatile.Read(ref _progressDispatchCount);

        public long OperationGeneration => Volatile.Read(ref _operationGeneration);

        internal long ActiveOperationGeneration => Volatile.Read(ref _activeOperationGeneration);

        private readonly Dictionary<long, int> _externalTaskCenterGenerations = new();

        internal bool IsTaskCenterHandledExternally => IsGenerationTaskCenterHandledExternally(ActiveOperationGeneration);

        internal bool IsGenerationTaskCenterHandledExternally(long generation)
        {
            lock (_lifecycleLock)
            {
                return _externalTaskCenterGenerations.TryGetValue(generation, out var depth) && depth > 0;
            }
        }

        internal IDisposable EnterExternalTaskCenterScope()
        {
            long generation;
            lock (_lifecycleLock)
            {
                generation = _activeOperationGeneration;
                if (_externalTaskCenterGenerations.TryGetValue(generation, out var depth))
                {
                    _externalTaskCenterGenerations[generation] = depth + 1;
                }
                else
                {
                    _externalTaskCenterGenerations[generation] = 1;
                }
            }

            return new ExternalTaskCenterScopeLease(this, generation);
        }

        private sealed class ExternalTaskCenterScopeLease : IDisposable
        {
            private ExportViewModel? _owner;
            private readonly long _generation;

            public ExternalTaskCenterScopeLease(ExportViewModel owner, long generation)
            {
                _owner = owner;
                _generation = generation;
            }

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                if (owner == null)
                {
                    return;
                }

                lock (owner._lifecycleLock)
                {
                    if (owner._externalTaskCenterGenerations.TryGetValue(_generation, out var depth))
                    {
                        if (depth <= 1)
                        {
                            owner._externalTaskCenterGenerations.Remove(_generation);
                        }
                        else
                        {
                            owner._externalTaskCenterGenerations[_generation] = depth - 1;
                        }
                    }
                }
            }
        }

        public static ExportOperationMode FromExportMode(ExportMode mode)
        {
            return mode switch
            {
                ExportMode.Convert => ExportOperationMode.Convert,
                ExportMode.Raw => ExportOperationMode.Raw,
                ExportMode.Dump => ExportOperationMode.Dump,
                _ => ExportOperationMode.Convert,
            };
        }

        public CancellationToken BeginExport(
            ExportMode mode,
            int totalCount,
            string? targetFolder = null,
            string? initialStatusText = null)
        {
            return BeginExport(FromExportMode(mode), totalCount, targetFolder, initialStatusText);
        }

        public CancellationToken BeginExport(
            ExportOperationMode mode,
            int totalCount,
            string? targetFolder = null,
            string? initialStatusText = null)
        {
            TryBeginExportCore(
                mode,
                totalCount,
                targetFolder,
                initialStatusText,
                suppressTaskCenterMirror: false,
                requireIdle: false,
                out var cancellationToken,
                out _);
            return cancellationToken;
        }

        internal bool TryBeginExport(
            ExportMode mode,
            int totalCount,
            string? targetFolder,
            string? initialStatusText,
            bool suppressTaskCenterMirror,
            out CancellationToken cancellationToken,
            out long generation)
        {
            return TryBeginExportCore(
                FromExportMode(mode),
                totalCount,
                targetFolder,
                initialStatusText,
                suppressTaskCenterMirror,
                requireIdle: true,
                out cancellationToken,
                out generation);
        }

        internal bool TryBeginExport(
            ExportOperationMode mode,
            int totalCount,
            string? targetFolder,
            string? initialStatusText,
            bool suppressTaskCenterMirror,
            out CancellationToken cancellationToken,
            out long generation)
        {
            return TryBeginExportCore(
                mode,
                totalCount,
                targetFolder,
                initialStatusText,
                suppressTaskCenterMirror,
                requireIdle: true,
                out cancellationToken,
                out generation);
        }

        private bool TryBeginExportCore(
            ExportOperationMode mode,
            int totalCount,
            string? targetFolder,
            string? initialStatusText,
            bool suppressTaskCenterMirror,
            bool requireIdle,
            out CancellationToken cancellationToken,
            out long generation)
        {
            if (mode == ExportOperationMode.None)
            {
                throw new ArgumentException("Export operation mode cannot be None.", nameof(mode));
            }

            CancellationTokenSource newCts;
            CancellationTokenSource? previousCts;
            var safeTotal = Math.Max(0, totalCount);
            var isExtracting = mode == ExportOperationMode.ExtractBundle;
            var isExporting = !isExtracting;

            lock (_lifecycleLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (requireIdle && Volatile.Read(ref _isBusyFlag) != 0)
                {
                    cancellationToken = CancellationToken.None;
                    generation = 0;
                    return false;
                }

                previousCts = _activeCts;
                newCts = new CancellationTokenSource();
                _activeCts = newCts;
                _lastStartedMode = mode;

                generation = Interlocked.Increment(ref _operationGeneration);
                Volatile.Write(ref _activeOperationGeneration, generation);
                if (_externalTaskCenterGenerations.Count > 0)
                {
                    _externalTaskCenterGenerations.Clear();
                }
                if (suppressTaskCenterMirror)
                {
                    _externalTaskCenterGenerations[generation] = 1;
                }

                Volatile.Write(ref _isBusyFlag, 1);
                Volatile.Write(ref _isExportingFlag, isExporting ? 1 : 0);
                Volatile.Write(ref _isExtractingFlag, isExtracting ? 1 : 0);
                Volatile.Write(ref _currentTotalCount, safeTotal);
                Volatile.Write(ref _lastReportedPercent, -1);
                var resetTicks = _clockTicksProvider() - _progressThrottleMs - 1;
                Interlocked.Exchange(ref _lastProgressDispatchTicks, resetTicks);
                Interlocked.Exchange(ref _lastStageDispatchTicks, resetTicks);
                Interlocked.Exchange(ref _lastStatusDispatchTicks, resetTicks);
                Interlocked.Exchange(ref _pendingProgressPayload, null);
                Interlocked.Exchange(ref _pendingStagePayload, null);
                Interlocked.Exchange(ref _pendingStatusPayload, null);
                Interlocked.Exchange(ref _progressDispatchCount, 0);
                Volatile.Write(ref _uiMaxCompletedCount, 0);
            }

            CancelAndDisposeQuietly(previousCts);

            var resolvedStatus = !string.IsNullOrWhiteSpace(initialStatusText)
                ? initialStatusText.Trim()
                : BuildStartingStatusText(mode, safeTotal);
            var cleanFolder = string.IsNullOrWhiteSpace(targetFolder) ? null : targetFolder;
            var capturedGeneration = generation;

            _dispatchToUi(() =>
            {
                if (Volatile.Read(ref _operationGeneration) != capturedGeneration)
                {
                    return;
                }

                _snapshotBatchDepth++;
                try
                {
                    ActiveMode = mode;
                    Status = ExportOperationStatus.Running;
                    IsExporting = isExporting;
                    IsExtracting = isExtracting;
                    IsBusy = true;
                    CanCancel = true;
                    IsCancellationRequested = false;
                    ProgressPercent = 0;
                    CompletedCount = 0;
                    TotalCount = safeTotal;
                    SucceededCount = 0;
                    SkippedCount = 0;
                    FailedCount = 0;
                    CurrentItemName = string.Empty;
                    LastErrorLogPath = null;
                    if (cleanFolder != null)
                    {
                        LastExportFolder = cleanFolder;
                    }
                    StatusText = resolvedStatus;
                }
                finally
                {
                    _snapshotBatchDepth--;
                }

                SnapshotApplied?.Invoke();
            });

            cancellationToken = newCts.Token;
            return true;
        }

        public void RequestCancel()
        {
            CancellationTokenSource? ctsToCancel = null;
            ExportOperationMode mode;
            long generation;

            lock (_lifecycleLock)
            {
                if (_activeCts == null || _activeCts.IsCancellationRequested)
                {
                    return;
                }

                ctsToCancel = _activeCts;
                mode = _lastStartedMode;
                generation = Volatile.Read(ref _operationGeneration);
            }

            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var cancellingText = mode == ExportOperationMode.ExtractBundle
                ? "Cancelling extraction..."
                : "Cancelling export...";

            _dispatchToUi(() =>
            {
                if (Volatile.Read(ref _operationGeneration) != generation)
                {
                    return;
                }

                _snapshotBatchDepth++;
                try
                {
                    CanCancel = false;
                    IsCancellationRequested = true;
                    if (IsBusy)
                    {
                        Status = ExportOperationStatus.Cancelling;
                        StatusText = cancellingText;
                    }
                }
                finally
                {
                    _snapshotBatchDepth--;
                }

                SnapshotApplied?.Invoke();
            });
        }

        public void ReportProgress(
            int completed,
            int total,
            string? currentItem = null,
            int succeeded = 0,
            int skipped = 0,
            int failed = 0,
            bool force = false)
        {
            var generation = Volatile.Read(ref _operationGeneration);
            var effectiveTotal = total > 0 ? total : Volatile.Read(ref _currentTotalCount);
            if (effectiveTotal < 0)
            {
                effectiveTotal = 0;
            }
            else if (total > 0)
            {
                Volatile.Write(ref _currentTotalCount, total);
            }

            var safeCompleted = effectiveTotal > 0
                ? Math.Clamp(completed, 0, effectiveTotal)
                : Math.Max(0, completed);
            var percent = effectiveTotal > 0
                ? Math.Clamp((int)((double)safeCompleted / effectiveTotal * 100.0), 0, 100)
                : 0;

            var isFinal = effectiveTotal > 0 && safeCompleted >= effectiveTotal;
            var prevPercent = Volatile.Read(ref _lastReportedPercent);
            var isFirst = safeCompleted == 1 && prevPercent < 0;
            var nowTicks = _clockTicksProvider();
            var prevTicks = Interlocked.Read(ref _lastProgressDispatchTicks);

            var percentChanged = percent > prevPercent;
            var timeElapsed = _progressThrottleMs == 0 || (nowTicks - prevTicks >= _progressThrottleMs);

            if (!force && !isFinal && !isFirst && !percentChanged && !timeElapsed)
            {
                return;
            }

            if (percentChanged)
            {
                var currentPrev = prevPercent;
                while (percent > currentPrev)
                {
                    var exchanged = Interlocked.CompareExchange(ref _lastReportedPercent, percent, currentPrev);
                    if (exchanged == currentPrev)
                    {
                        break;
                    }
                    currentPrev = exchanged;
                }
                Interlocked.Exchange(ref _lastProgressDispatchTicks, nowTicks);
            }
            else if (force || isFinal || isFirst)
            {
                if (percent > prevPercent)
                {
                    Interlocked.Exchange(ref _lastReportedPercent, percent);
                }
                Interlocked.Exchange(ref _lastProgressDispatchTicks, nowTicks);
            }
            else
            {
                if (Interlocked.CompareExchange(ref _lastProgressDispatchTicks, nowTicks, prevTicks) != prevTicks)
                {
                    return;
                }
            }

            Interlocked.Increment(ref _progressDispatchCount);

            var payload = new PendingProgressPayload(
                generation,
                effectiveTotal,
                safeCompleted,
                percent,
                Math.Max(0, succeeded),
                Math.Max(0, skipped),
                Math.Max(0, failed),
                currentItem ?? string.Empty,
                force);
            Interlocked.Exchange(ref _pendingProgressPayload, payload);

            if (Interlocked.CompareExchange(ref _progressFlushQueued, 1, 0) == 0)
            {
                _dispatchToUi(DrainPendingProgressOnUi);
            }
        }

        private void DrainPendingProgressOnUi()
        {
            Interlocked.Exchange(ref _progressFlushQueued, 0);
            var payload = Interlocked.Exchange(ref _pendingProgressPayload, null);
            if (payload == null || Volatile.Read(ref _operationGeneration) != payload.Generation)
            {
                return;
            }

            // Prevent out-of-order concurrent worker posts from regressing progress backwards.
            var priorCompleted = Volatile.Read(ref _uiMaxCompletedCount);
            if (!payload.Force && payload.SafeCompleted < priorCompleted)
            {
                return;
            }

            Volatile.Write(ref _uiMaxCompletedCount, payload.SafeCompleted);
            var anyChanged = false;
            _snapshotBatchDepth++;
            try
            {
                if (_totalCount != payload.EffectiveTotal) { TotalCount = payload.EffectiveTotal; anyChanged = true; }
                if (_completedCount != payload.SafeCompleted) { CompletedCount = payload.SafeCompleted; anyChanged = true; }
                if (_progressPercent != payload.Percent) { ProgressPercent = payload.Percent; anyChanged = true; }
                if (_succeededCount != payload.SafeSucceeded) { SucceededCount = payload.SafeSucceeded; anyChanged = true; }
                if (_skippedCount != payload.SafeSkipped) { SkippedCount = payload.SafeSkipped; anyChanged = true; }
                if (_failedCount != payload.SafeFailed) { FailedCount = payload.SafeFailed; anyChanged = true; }
                if (!string.Equals(_currentItemName, payload.SafeItem, StringComparison.Ordinal)) { CurrentItemName = payload.SafeItem; anyChanged = true; }
            }
            finally
            {
                _snapshotBatchDepth--;
            }

            if (anyChanged)
            {
                SnapshotApplied?.Invoke();
            }
        }

        public void UpdateStatusText(string? statusText)
            => UpdateStatusTextCore(expectedGeneration: null, statusText);

        internal void UpdateStatusTextForGeneration(long expectedGeneration, string? statusText)
            => UpdateStatusTextCore(expectedGeneration, statusText);

        private void UpdateStatusTextCore(long? expectedGeneration, string? statusText)
        {
            long generation;
            lock (_lifecycleLock)
            {
                if (_disposed || (expectedGeneration.HasValue && _activeOperationGeneration != expectedGeneration.Value))
                {
                    return;
                }

                generation = Volatile.Read(ref _operationGeneration);
            }

            var cleanText = statusText ?? string.Empty;
            Interlocked.Exchange(ref _pendingStatusPayload, new PendingStatusPayload(generation, cleanText));

            var nowTicks = _clockTicksProvider();
            var prevTicks = Interlocked.Read(ref _lastStatusDispatchTicks);
            var timeElapsed = _progressThrottleMs == 0 || (nowTicks - prevTicks >= _progressThrottleMs);

            if (timeElapsed)
            {
                Interlocked.Exchange(ref _lastStatusDispatchTicks, nowTicks);
                if (Interlocked.CompareExchange(ref _statusFlushQueued, 1, 0) == 0)
                {
                    _dispatchToUi(DrainPendingStatusOnUi);
                }

                return;
            }

            ScheduleTrailingFlush(Math.Max(1, _progressThrottleMs - (int)Math.Max(0, nowTicks - prevTicks)));
        }

        private void DrainPendingStatusOnUi()
        {
            Interlocked.Exchange(ref _statusFlushQueued, 0);
            var payload = Interlocked.Exchange(ref _pendingStatusPayload, null);
            if (payload == null || Volatile.Read(ref _operationGeneration) != payload.Generation)
            {
                return;
            }

            StatusText = payload.CleanText;
        }

        public void ReportStageProgress(int percent, string? statusText = null)
            => ReportStageProgressCore(expectedGeneration: null, percent, statusText);

        internal void ReportStageProgressForGeneration(long expectedGeneration, int percent, string? statusText = null)
            => ReportStageProgressCore(expectedGeneration, percent, statusText);

        private void ReportStageProgressCore(long? expectedGeneration, int percent, string? statusText)
        {
            long generation;
            lock (_lifecycleLock)
            {
                if (_disposed || (expectedGeneration.HasValue && _activeOperationGeneration != expectedGeneration.Value))
                {
                    return;
                }

                generation = Volatile.Read(ref _operationGeneration);
            }

            var clampedPercent = Math.Clamp(percent, 0, 100);
            Volatile.Write(ref _lastReportedPercent, clampedPercent);

            var hasStatus = statusText != null;
            var cleanText = statusText ?? string.Empty;
            Interlocked.Exchange(ref _pendingStagePayload, new PendingStagePayload(generation, clampedPercent, hasStatus, cleanText));

            var isBoundary = clampedPercent == 0 || clampedPercent >= 100;
            var nowTicks = _clockTicksProvider();
            var prevTicks = Interlocked.Read(ref _lastStageDispatchTicks);
            var timeElapsed = _progressThrottleMs == 0 || (nowTicks - prevTicks >= _progressThrottleMs);

            if (!isBoundary && !timeElapsed)
            {
                ScheduleTrailingFlush(Math.Max(1, _progressThrottleMs - (int)Math.Max(0, nowTicks - prevTicks)));
                return;
            }

            Interlocked.Exchange(ref _lastStageDispatchTicks, nowTicks);
            Interlocked.Increment(ref _progressDispatchCount);

            if (Interlocked.CompareExchange(ref _stageFlushQueued, 1, 0) == 0)
            {
                _dispatchToUi(DrainPendingStageOnUi);
            }
        }

        private void DrainPendingStageOnUi()
        {
            Interlocked.Exchange(ref _stageFlushQueued, 0);
            var payload = Interlocked.Exchange(ref _pendingStagePayload, null);
            if (payload == null || Volatile.Read(ref _operationGeneration) != payload.Generation)
            {
                return;
            }

            var anyChanged = false;
            _snapshotBatchDepth++;
            try
            {
                if (_progressPercent != payload.ClampedPercent) { ProgressPercent = payload.ClampedPercent; anyChanged = true; }
                if (payload.HasStatus && !string.Equals(_statusText, payload.CleanText, StringComparison.Ordinal))
                {
                    StatusText = payload.CleanText;
                    anyChanged = true;
                }
            }
            finally
            {
                _snapshotBatchDepth--;
            }

            if (anyChanged)
            {
                SnapshotApplied?.Invoke();
            }
        }

        private void ScheduleTrailingFlush(int delayMs)
        {
            if (_progressThrottleMs <= 0)
            {
                return;
            }

            lock (_timerLock)
            {
                if (_disposed)
                {
                    return;
                }

                if (_trailingFlushTimer == null)
                {
                    _trailingFlushTimer = new Timer(OnTrailingFlushTimerElapsed, null, delayMs, Timeout.Infinite);
                }
                else
                {
                    _trailingFlushTimer.Change(delayMs, Timeout.Infinite);
                }
            }
        }

        private void OnTrailingFlushTimerElapsed(object? state)
        {
            if (_disposed)
            {
                return;
            }

            if (Volatile.Read(ref _pendingStatusPayload) != null
                && Interlocked.CompareExchange(ref _statusFlushQueued, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _lastStatusDispatchTicks, _clockTicksProvider());
                _dispatchToUi(DrainPendingStatusOnUi);
            }

            if (Volatile.Read(ref _pendingStagePayload) != null
                && Interlocked.CompareExchange(ref _stageFlushQueued, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _lastStageDispatchTicks, _clockTicksProvider());
                Interlocked.Increment(ref _progressDispatchCount);
                _dispatchToUi(DrainPendingStageOnUi);
            }
        }

        public void Complete(
            int succeeded,
            int skipped = 0,
            int failed = 0,
            string? statusText = null,
            string? errorLogPath = null,
            bool wasCancelled = false)
            => CompleteCore(expectedGeneration: null, succeeded, skipped, failed, statusText, errorLogPath, wasCancelled);

        internal void CompleteForGeneration(
            long expectedGeneration,
            int succeeded,
            int skipped = 0,
            int failed = 0,
            string? statusText = null,
            string? errorLogPath = null,
            bool wasCancelled = false)
            => CompleteCore(expectedGeneration, succeeded, skipped, failed, statusText, errorLogPath, wasCancelled);

        private void CompleteCore(
            long? expectedGeneration,
            int succeeded,
            int skipped,
            int failed,
            string? statusText,
            string? errorLogPath,
            bool wasCancelled)
        {
            CancellationTokenSource? ctsToDispose;
            ExportOperationMode completedMode;
            bool effectiveCancelled;
            long generation;
            int totalHint;

            lock (_lifecycleLock)
            {
                if (expectedGeneration.HasValue && _activeOperationGeneration != expectedGeneration.Value)
                {
                    return;
                }

                ctsToDispose = _activeCts;
                effectiveCancelled = wasCancelled || (ctsToDispose?.IsCancellationRequested ?? false);
                _activeCts = null;
                completedMode = _lastStartedMode;
                totalHint = Volatile.Read(ref _currentTotalCount);
                Volatile.Write(ref _isBusyFlag, 0);
                Volatile.Write(ref _isExportingFlag, 0);
                Volatile.Write(ref _isExtractingFlag, 0);
                Interlocked.Exchange(ref _pendingProgressPayload, null);
                Interlocked.Exchange(ref _pendingStagePayload, null);
                Interlocked.Exchange(ref _pendingStatusPayload, null);
                generation = Interlocked.Increment(ref _operationGeneration);
            }

            DisposeQuietly(ctsToDispose);

            var safeSucceeded = Math.Max(0, succeeded);
            var safeSkipped = Math.Max(0, skipped);
            var safeFailed = Math.Max(0, failed);
            var summedCompleted = safeSucceeded + safeSkipped + safeFailed;
            var finalTotal = totalHint > 0 ? Math.Max(totalHint, summedCompleted) : summedCompleted;
            var finalCompleted = effectiveCancelled
                ? Math.Min(finalTotal > 0 ? finalTotal : summedCompleted, Math.Max(summedCompleted, Volatile.Read(ref _uiMaxCompletedCount)))
                : (finalTotal > 0 ? Math.Max(finalTotal, summedCompleted) : summedCompleted);
            var finalPercent = effectiveCancelled
                ? (finalTotal > 0 ? Math.Clamp((int)((double)finalCompleted / finalTotal * 100.0), 0, 100) : 0)
                : 100;

            var cleanErrorLog = string.IsNullOrWhiteSpace(errorLogPath) ? null : errorLogPath;
            var resolvedStatus = !string.IsNullOrWhiteSpace(statusText)
                ? statusText.Trim()
                : BuildCompletionStatusText(completedMode, safeSucceeded, safeSkipped, safeFailed, cleanErrorLog, effectiveCancelled);

            _dispatchToUi(() =>
            {
                if (Volatile.Read(ref _operationGeneration) != generation)
                {
                    return;
                }

                _snapshotBatchDepth++;
                try
                {
                    IsExporting = false;
                    IsExtracting = false;
                    IsBusy = false;
                    CanCancel = false;
                    IsCancellationRequested = effectiveCancelled;
                    ActiveMode = ExportOperationMode.None;
                    Status = effectiveCancelled ? ExportOperationStatus.Cancelled : ExportOperationStatus.Completed;
                    TotalCount = finalTotal;
                    CompletedCount = finalCompleted;
                    SucceededCount = safeSucceeded;
                    SkippedCount = safeSkipped;
                    FailedCount = safeFailed;
                    ProgressPercent = finalPercent;
                    CurrentItemName = string.Empty;
                    LastErrorLogPath = cleanErrorLog;
                    StatusText = resolvedStatus;
                }
                finally
                {
                    _snapshotBatchDepth--;
                }

                SnapshotApplied?.Invoke();
            });
        }

        public void Fail(string errorMessage, string? errorLogPath = null)
            => FailCore(expectedGeneration: null, errorMessage, errorLogPath);

        internal void FailForGeneration(long expectedGeneration, string errorMessage, string? errorLogPath = null)
            => FailCore(expectedGeneration, errorMessage, errorLogPath);

        private void FailCore(long? expectedGeneration, string errorMessage, string? errorLogPath)
        {
            CancellationTokenSource? ctsToDispose;
            long generation;

            lock (_lifecycleLock)
            {
                if (expectedGeneration.HasValue && _activeOperationGeneration != expectedGeneration.Value)
                {
                    return;
                }

                ctsToDispose = _activeCts;
                _activeCts = null;
                Volatile.Write(ref _isBusyFlag, 0);
                Volatile.Write(ref _isExportingFlag, 0);
                Volatile.Write(ref _isExtractingFlag, 0);
                Interlocked.Exchange(ref _pendingProgressPayload, null);
                Interlocked.Exchange(ref _pendingStagePayload, null);
                Interlocked.Exchange(ref _pendingStatusPayload, null);
                generation = Interlocked.Increment(ref _operationGeneration);
            }

            DisposeQuietly(ctsToDispose);

            var cleanError = string.IsNullOrWhiteSpace(errorMessage)
                ? "Export failed."
                : errorMessage.Trim();
            var cleanErrorLog = string.IsNullOrWhiteSpace(errorLogPath) ? null : errorLogPath;

            _dispatchToUi(() =>
            {
                if (Volatile.Read(ref _operationGeneration) != generation)
                {
                    return;
                }

                _snapshotBatchDepth++;
                try
                {
                    IsExporting = false;
                    IsExtracting = false;
                    IsBusy = false;
                    CanCancel = false;
                    ActiveMode = ExportOperationMode.None;
                    Status = ExportOperationStatus.Failed;
                    CurrentItemName = string.Empty;
                    if (cleanErrorLog != null)
                    {
                        LastErrorLogPath = cleanErrorLog;
                    }
                    StatusText = cleanError;
                }
                finally
                {
                    _snapshotBatchDepth--;
                }

                SnapshotApplied?.Invoke();
            });
        }

        public void Reset()
        {
            CancellationTokenSource? ctsToCancel;
            long generation;

            lock (_lifecycleLock)
            {
                ctsToCancel = _activeCts;
                _activeCts = null;
                _lastStartedMode = ExportOperationMode.None;
                generation = Interlocked.Increment(ref _operationGeneration);
                Volatile.Write(ref _activeOperationGeneration, 0);
                _externalTaskCenterGenerations.Clear();
                Volatile.Write(ref _isBusyFlag, 0);
                Volatile.Write(ref _isExportingFlag, 0);
                Volatile.Write(ref _isExtractingFlag, 0);
                Volatile.Write(ref _currentTotalCount, 0);
                Volatile.Write(ref _lastReportedPercent, -1);
                var resetTicks = _clockTicksProvider() - _progressThrottleMs - 1;
                Interlocked.Exchange(ref _lastProgressDispatchTicks, resetTicks);
                Interlocked.Exchange(ref _lastStageDispatchTicks, resetTicks);
                Interlocked.Exchange(ref _lastStatusDispatchTicks, resetTicks);
                Interlocked.Exchange(ref _pendingProgressPayload, null);
                Interlocked.Exchange(ref _pendingStagePayload, null);
                Interlocked.Exchange(ref _pendingStatusPayload, null);
                Interlocked.Exchange(ref _progressDispatchCount, 0);
                Volatile.Write(ref _uiMaxCompletedCount, 0);
            }

            CancelAndDisposeQuietly(ctsToCancel);

            _dispatchToUi(() =>
            {
                if (Volatile.Read(ref _operationGeneration) != generation)
                {
                    return;
                }

                _snapshotBatchDepth++;
                try
                {
                    IsExporting = false;
                    IsExtracting = false;
                    IsBusy = false;
                    CanCancel = false;
                    IsCancellationRequested = false;
                    ProgressPercent = 0;
                    CompletedCount = 0;
                    TotalCount = 0;
                    SucceededCount = 0;
                    SkippedCount = 0;
                    FailedCount = 0;
                    CurrentItemName = string.Empty;
                    StatusText = string.Empty;
                    LastExportFolder = string.Empty;
                    LastErrorLogPath = null;
                    ActiveMode = ExportOperationMode.None;
                    Status = ExportOperationStatus.Idle;
                }
                finally
                {
                    _snapshotBatchDepth--;
                }

                SnapshotApplied?.Invoke();
            });
        }

        public void Dispose()
        {
            CancellationTokenSource? ctsToCancel;
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                ctsToCancel = _activeCts;
                _activeCts = null;
                Volatile.Write(ref _isBusyFlag, 0);
                Volatile.Write(ref _isExportingFlag, 0);
                Volatile.Write(ref _isExtractingFlag, 0);
                _externalTaskCenterGenerations.Clear();
                Interlocked.Exchange(ref _pendingProgressPayload, null);
                Interlocked.Exchange(ref _pendingStagePayload, null);
                Interlocked.Exchange(ref _pendingStatusPayload, null);
                Interlocked.Increment(ref _operationGeneration);
            }

            lock (_timerLock)
            {
                _trailingFlushTimer?.Dispose();
                _trailingFlushTimer = null;
            }

            CancelAndDisposeQuietly(ctsToCancel);
        }

        private static string BuildStartingStatusText(ExportOperationMode mode, int totalCount)
        {
            return mode switch
            {
                ExportOperationMode.ExtractBundle => totalCount > 0 ? $"Extracting {totalCount:N0} files..." : "Extracting files...",
                ExportOperationMode.XmlList => "Exporting asset list to XML...",
                ExportOperationMode.SplitObjects => totalCount > 0 ? $"Exporting {totalCount:N0} objects..." : "Exporting objects...",
                ExportOperationMode.Animator => "Exporting animator...",
                _ => totalCount > 0 ? $"Exporting {totalCount:N0} assets..." : "Exporting assets...",
            };
        }

        private static string BuildCompletionStatusText(
            ExportOperationMode mode,
            int succeeded,
            int skipped,
            int failed,
            string? errorLogPath,
            bool wasCancelled)
        {
            string status;
            if (wasCancelled)
            {
                status = mode == ExportOperationMode.ExtractBundle
                    ? $"Extraction cancelled after {succeeded} files."
                    : $"Export cancelled after {succeeded} assets.";
            }
            else if (mode == ExportOperationMode.ExtractBundle)
            {
                status = $"Finished extracting {succeeded} files.";
            }
            else if (mode == ExportOperationMode.XmlList)
            {
                status = $"Finished exporting asset list to XML with {succeeded} items.";
            }
            else if (mode == ExportOperationMode.SplitObjects)
            {
                status = succeeded == 0 ? "Nothing exported." : $"Finished exporting {succeeded} objects.";
            }
            else
            {
                status = succeeded == 0 ? "Nothing exported." : $"Finished exporting {succeeded} assets.";
            }

            if (skipped > 0)
            {
                status += $" {skipped} skipped (already exported or unsupported).";
            }

            if (failed > 0)
            {
                status += $" {failed} failed.";
            }

            if (!string.IsNullOrWhiteSpace(errorLogPath))
            {
                status += $" Error report: {ExtractFileNameCrossPlatform(errorLogPath)}.";
            }

            return status;
        }

        private static string ExtractFileNameCrossPlatform(string path)
        {
            var span = path.AsSpan().Trim().TrimEnd("/\\");
            if (span.IsEmpty)
            {
                return string.Empty;
            }

            var sepIndex = span.LastIndexOfAny('/', '\\');
            return sepIndex >= 0 ? span[(sepIndex + 1)..].ToString() : span.ToString();
        }

        private static void CancelAndDisposeQuietly(CancellationTokenSource? cts)
        {
            if (cts == null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch
            {
            }

            DisposeQuietly(cts);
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
    }
}
