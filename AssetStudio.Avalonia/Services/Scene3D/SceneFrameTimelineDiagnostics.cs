#nullable enable
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal enum SceneFrameStageKind
{
    InputCapture = 0,
    WorkerQueue = 1,
    WorkerRender = 2,
    GpuExecution = 3,
    CopyOrCompose = 4,
    CompositorPresent = 5
}

internal enum SceneFrameOutcomeKind
{
    InFlight = 0,
    Presented = 1,
    SkippedUnchanged = 2,
    Superseded = 3,
    Canceled = 4,
    DroppedInvalidPayload = 5,
    DroppedStaleGeneration = 6,
    DroppedResizeMismatch = 7,
    BusySlot = 8,
    TimedOut = 9,
    Faulted = 10
}

internal readonly record struct SceneFrameCorrelation(
    int Generation,
    long RenderSequence,
    long CameraRevision,
    long PresentSequence,
    ulong GpuFrameId,
    ulong GpuSubmission,
    ulong BridgeReadyFence,
    int Width,
    int Height,
    int PresentSlot);

internal readonly record struct SceneFrameTimelineRecord(
    SceneFrameCorrelation Correlation,
    SceneFrameOutcomeKind Outcome,
    string? Reason,
    long InputTimestamp,
    long WorkerEnqueueTimestamp,
    long WorkerStartTimestamp,
    long WorkerEndTimestamp,
    long GpuStartTimestamp,
    long GpuEndTimestamp,
    long CopyComposeStartTimestamp,
    long CopyComposeEndTimestamp,
    long PresentSubmitTimestamp,
    long PresentCompleteTimestamp,
    double WallTotalMilliseconds,
    double UnionActiveStageMilliseconds,
    double QueueWaitMilliseconds,
    double WorkerRenderMilliseconds,
    double GpuMilliseconds,
    double CopyComposeMilliseconds,
    double PresentMilliseconds,
    D3D12BridgeSlotTelemetry[]? BridgeSlots);

internal readonly record struct SceneFrameTimelineSnapshot(
    long TotalSubmitted,
    long TotalPresented,
    long TotalSkipped,
    long TotalCanceled,
    long TotalDropped,
    long TotalSuperseded,
    long TotalBusyRejections,
    long TotalTimeouts,
    long TotalFaults,
    SceneFrameTimelineRecord[] Entries);

internal sealed class SceneFrameTimelineRing
{
    private struct Entry
    {
        internal int Generation;
        internal long RenderSequence;
        internal long CameraRevision;
        internal long PresentSequence;
        internal ulong GpuFrameId;
        internal ulong GpuSubmission;
        internal ulong BridgeReadyFence;
        internal int Width;
        internal int Height;
        internal int PresentSlot;
        internal SceneFrameOutcomeKind Outcome;
        internal string? Reason;
        internal long InputTimestamp;
        internal long WorkerEnqueueTimestamp;
        internal long WorkerStartTimestamp;
        internal long WorkerEndTimestamp;
        internal long GpuStartTimestamp;
        internal long GpuEndTimestamp;
        internal long CopyComposeStartTimestamp;
        internal long CopyComposeEndTimestamp;
        internal long PresentSubmitTimestamp;
        internal long PresentCompleteTimestamp;
        internal D3D12BridgeSlotTelemetry[]? BridgeSlots;
    }

    private readonly Lock _lock = new();
    private readonly Entry[] _entries;
    private readonly Func<long> _getTimestamp;
    private readonly long _frequency;
    private int _writeIndex;
    private int _count;

    private long _totalSubmitted;
    private long _totalPresented;
    private long _totalSkipped;
    private long _totalCanceled;
    private long _totalDropped;
    private long _totalSuperseded;
    private long _totalBusyRejections;
    private long _totalTimeouts;
    private long _totalFaults;

    internal SceneFrameTimelineRing(
        int capacity = 256,
        Func<long>? timestampProvider = null,
        long? timestampFrequency = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _entries = new Entry[capacity];
        _getTimestamp = timestampProvider ?? Stopwatch.GetTimestamp;
        _frequency = timestampFrequency is > 0 ? timestampFrequency.Value : Stopwatch.Frequency;
    }

    internal int Capacity => _entries.Length;

    internal void BeginFrame(
        int generation,
        long renderSequence,
        long cameraRevision,
        int width,
        int height,
        long inputTimestamp = 0,
        long enqueueTimestamp = 0)
    {
        long now = enqueueTimestamp > 0 ? enqueueTimestamp : _getTimestamp();
        long inputTs = inputTimestamp > 0 ? inputTimestamp : now;
        lock (_lock)
        {
            _entries[_writeIndex] = new Entry
            {
                Generation = generation,
                RenderSequence = renderSequence,
                CameraRevision = cameraRevision,
                Width = width,
                Height = height,
                PresentSlot = -1,
                Outcome = SceneFrameOutcomeKind.InFlight,
                InputTimestamp = inputTs,
                WorkerEnqueueTimestamp = now
            };
            _writeIndex = (_writeIndex + 1) % _entries.Length;
            if (_count < _entries.Length)
            {
                _count++;
            }
            _totalSubmitted++;
        }
    }

    internal void MarkWorkerStart(int generation, long renderSequence, long timestamp = 0)
    {
        long ts = timestamp > 0 ? timestamp : _getTimestamp();
        lock (_lock)
        {
            int idx = FindIndexLocked(generation, renderSequence);
            if (idx >= 0)
            {
                _entries[idx].WorkerStartTimestamp = ts;
            }
        }
    }

    internal void MarkRenderCompleted(
        int generation,
        long renderSequence,
        long renderStartTimestamp,
        long renderEndTimestamp,
        ulong gpuFrameId,
        ulong gpuSubmission,
        long gpuStartTimestamp = 0,
        long gpuEndTimestamp = 0,
        long copyComposeStartTimestamp = 0,
        long copyComposeEndTimestamp = 0,
        ulong bridgeReadyFence = 0,
        int presentSlot = -1)
    {
        lock (_lock)
        {
            int idx = FindIndexLocked(generation, renderSequence);
            if (idx < 0)
            {
                return;
            }

            ref var entry = ref _entries[idx];
            if (renderStartTimestamp > 0 && entry.WorkerStartTimestamp == 0)
            {
                entry.WorkerStartTimestamp = renderStartTimestamp;
            }
            if (renderEndTimestamp > 0)
            {
                entry.WorkerEndTimestamp = renderEndTimestamp;
            }
            if (gpuFrameId != 0)
            {
                entry.GpuFrameId = gpuFrameId;
            }
            if (gpuSubmission != 0)
            {
                entry.GpuSubmission = gpuSubmission;
            }
            if (gpuStartTimestamp > 0)
            {
                entry.GpuStartTimestamp = gpuStartTimestamp;
            }
            if (gpuEndTimestamp > 0)
            {
                entry.GpuEndTimestamp = gpuEndTimestamp;
            }
            if (copyComposeStartTimestamp > 0)
            {
                entry.CopyComposeStartTimestamp = copyComposeStartTimestamp;
            }
            if (copyComposeEndTimestamp > 0)
            {
                entry.CopyComposeEndTimestamp = copyComposeEndTimestamp;
            }
            if (bridgeReadyFence != 0)
            {
                entry.BridgeReadyFence = bridgeReadyFence;
            }
            if (presentSlot >= 0)
            {
                entry.PresentSlot = presentSlot;
            }
        }
    }

    internal void MarkPresentSubmitted(
        int generation,
        long renderSequence,
        long presentSequence,
        int presentSlot,
        ulong bridgeReadyFence = 0,
        long timestamp = 0)
    {
        long ts = timestamp > 0 ? timestamp : _getTimestamp();
        lock (_lock)
        {
            int idx = FindIndexLocked(generation, renderSequence);
            if (idx < 0)
            {
                return;
            }

            ref var entry = ref _entries[idx];
            entry.PresentSequence = presentSequence;
            if (presentSlot >= 0)
            {
                entry.PresentSlot = presentSlot;
            }
            if (bridgeReadyFence != 0)
            {
                entry.BridgeReadyFence = bridgeReadyFence;
            }
            entry.PresentSubmitTimestamp = ts;
        }
    }

    internal void MarkPresentCompleted(
        int generation,
        long renderSequence,
        long timestamp = 0,
        D3D12BridgeSlotTelemetry[]? bridgeSlots = null)
    {
        long ts = timestamp > 0 ? timestamp : _getTimestamp();
        lock (_lock)
        {
            int idx = FindIndexLocked(generation, renderSequence);
            if (idx < 0)
            {
                return;
            }

            ref var entry = ref _entries[idx];
            entry.PresentCompleteTimestamp = ts;
            if (bridgeSlots != null)
            {
                entry.BridgeSlots = bridgeSlots;
            }
            if (entry.Outcome == SceneFrameOutcomeKind.InFlight)
            {
                entry.Outcome = SceneFrameOutcomeKind.Presented;
                _totalPresented++;
            }
        }
    }

    internal void MarkOutcome(
        int generation,
        long renderSequence,
        SceneFrameOutcomeKind outcome,
        string? reason = null,
        long timestamp = 0,
        D3D12BridgeSlotTelemetry[]? bridgeSlots = null)
    {
        long ts = timestamp > 0 ? timestamp : _getTimestamp();
        lock (_lock)
        {
            int idx = FindIndexLocked(generation, renderSequence);
            if (idx < 0)
            {
                IncrementOutcomeCounterLocked(outcome);
                return;
            }

            ref var entry = ref _entries[idx];
            if (entry.PresentCompleteTimestamp == 0 && entry.PresentSubmitTimestamp > 0)
            {
                entry.PresentCompleteTimestamp = ts;
            }
            else if (entry.WorkerEndTimestamp == 0 && entry.WorkerStartTimestamp > 0)
            {
                entry.WorkerEndTimestamp = ts;
            }

            if (bridgeSlots != null)
            {
                entry.BridgeSlots = bridgeSlots;
            }

            if (entry.Outcome == SceneFrameOutcomeKind.InFlight || outcome == SceneFrameOutcomeKind.TimedOut)
            {
                bool wasInFlight = entry.Outcome == SceneFrameOutcomeKind.InFlight;
                entry.Outcome = outcome;
                entry.Reason = reason;
                if (wasInFlight)
                {
                    IncrementOutcomeCounterLocked(outcome);
                }
            }
        }
    }

    internal SceneFrameTimelineSnapshot CaptureSnapshot(int maxEntries = 0)
    {
        lock (_lock)
        {
            int count = maxEntries > 0 ? Math.Min(_count, maxEntries) : _count;
            var records = count == 0 ? Array.Empty<SceneFrameTimelineRecord>() : new SceneFrameTimelineRecord[count];
            int oldestIndex = _count == _entries.Length ? _writeIndex : 0;
            int skip = _count - count;
            for (int i = 0; i < count; i++)
            {
                ref readonly var e = ref _entries[(oldestIndex + skip + i) % _entries.Length];
                records[i] = BuildRecord(in e, _frequency);
            }

            return new SceneFrameTimelineSnapshot(
                TotalSubmitted: _totalSubmitted,
                TotalPresented: _totalPresented,
                TotalSkipped: _totalSkipped,
                TotalCanceled: _totalCanceled,
                TotalDropped: _totalDropped,
                TotalSuperseded: _totalSuperseded,
                TotalBusyRejections: _totalBusyRejections,
                TotalTimeouts: _totalTimeouts,
                TotalFaults: _totalFaults,
                Entries: records);
        }
    }

    internal static double ComputeMergedIntervalMilliseconds(
        ReadOnlySpan<(long Start, long End)> intervals,
        long frequency)
    {
        if (intervals.IsEmpty || frequency <= 0)
        {
            return 0.0;
        }

        Span<(long Start, long End)> valid = intervals.Length <= 16
            ? stackalloc (long Start, long End)[intervals.Length]
            : new (long Start, long End)[intervals.Length];
        int n = 0;
        for (int i = 0; i < intervals.Length; i++)
        {
            var span = intervals[i];
            if (span.Start > 0 && span.End > span.Start)
            {
                valid[n++] = span;
            }
        }

        if (n == 0)
        {
            return 0.0;
        }

        // Insertion sort (tiny N <= 6) avoids allocations and closures.
        for (int i = 1; i < n; i++)
        {
            var key = valid[i];
            int j = i - 1;
            while (j >= 0 && (valid[j].Start > key.Start || (valid[j].Start == key.Start && valid[j].End > key.End)))
            {
                valid[j + 1] = valid[j];
                j--;
            }
            valid[j + 1] = key;
        }

        long mergedTicks = 0;
        long curStart = valid[0].Start;
        long curEnd = valid[0].End;
        for (int i = 1; i < n; i++)
        {
            var next = valid[i];
            if (next.Start <= curEnd)
            {
                if (next.End > curEnd)
                {
                    curEnd = next.End;
                }
            }
            else
            {
                mergedTicks += curEnd - curStart;
                curStart = next.Start;
                curEnd = next.End;
            }
        }

        mergedTicks += curEnd - curStart;
        return mergedTicks * 1000.0 / frequency;
    }

    private static SceneFrameTimelineRecord BuildRecord(in Entry e, long frequency)
    {
        long firstStart = e.InputTimestamp > 0 ? e.InputTimestamp : e.WorkerEnqueueTimestamp;
        long lastEnd = Math.Max(
            Math.Max(e.PresentCompleteTimestamp, e.PresentSubmitTimestamp),
            Math.Max(Math.Max(e.CopyComposeEndTimestamp, e.GpuEndTimestamp), e.WorkerEndTimestamp));
        double wallMs = firstStart > 0 && lastEnd > firstStart
            ? (lastEnd - firstStart) * 1000.0 / frequency
            : 0.0;

        Span<(long Start, long End)> stages =
        [
            (e.WorkerEnqueueTimestamp, e.WorkerStartTimestamp),
            (e.WorkerStartTimestamp, e.WorkerEndTimestamp),
            (e.GpuStartTimestamp, e.GpuEndTimestamp),
            (e.CopyComposeStartTimestamp, e.CopyComposeEndTimestamp),
            (e.PresentSubmitTimestamp, e.PresentCompleteTimestamp)
        ];

        double unionMs = ComputeMergedIntervalMilliseconds(stages, frequency);
        double queueMs = IntervalMs(e.WorkerEnqueueTimestamp, e.WorkerStartTimestamp, frequency);
        double renderMs = IntervalMs(e.WorkerStartTimestamp, e.WorkerEndTimestamp, frequency);
        double gpuMs = IntervalMs(e.GpuStartTimestamp, e.GpuEndTimestamp, frequency);
        double composeMs = IntervalMs(e.CopyComposeStartTimestamp, e.CopyComposeEndTimestamp, frequency);
        double presentMs = IntervalMs(e.PresentSubmitTimestamp, e.PresentCompleteTimestamp, frequency);

        return new SceneFrameTimelineRecord(
            Correlation: new SceneFrameCorrelation(
                e.Generation,
                e.RenderSequence,
                e.CameraRevision,
                e.PresentSequence,
                e.GpuFrameId,
                e.GpuSubmission,
                e.BridgeReadyFence,
                e.Width,
                e.Height,
                e.PresentSlot),
            Outcome: e.Outcome,
            Reason: e.Reason,
            InputTimestamp: e.InputTimestamp,
            WorkerEnqueueTimestamp: e.WorkerEnqueueTimestamp,
            WorkerStartTimestamp: e.WorkerStartTimestamp,
            WorkerEndTimestamp: e.WorkerEndTimestamp,
            GpuStartTimestamp: e.GpuStartTimestamp,
            GpuEndTimestamp: e.GpuEndTimestamp,
            CopyComposeStartTimestamp: e.CopyComposeStartTimestamp,
            CopyComposeEndTimestamp: e.CopyComposeEndTimestamp,
            PresentSubmitTimestamp: e.PresentSubmitTimestamp,
            PresentCompleteTimestamp: e.PresentCompleteTimestamp,
            WallTotalMilliseconds: wallMs,
            UnionActiveStageMilliseconds: unionMs,
            QueueWaitMilliseconds: queueMs,
            WorkerRenderMilliseconds: renderMs,
            GpuMilliseconds: gpuMs,
            CopyComposeMilliseconds: composeMs,
            PresentMilliseconds: presentMs,
            BridgeSlots: e.BridgeSlots);
    }

    private static double IntervalMs(long start, long end, long frequency) =>
        start > 0 && end > start && frequency > 0
            ? (end - start) * 1000.0 / frequency
            : 0.0;

    private int FindIndexLocked(int generation, long renderSequence)
    {
        for (int offset = 1; offset <= _count; offset++)
        {
            int idx = (_writeIndex - offset + _entries.Length) % _entries.Length;
            if (_entries[idx].Generation == generation && _entries[idx].RenderSequence == renderSequence)
            {
                return idx;
            }
        }
        return -1;
    }

    private void IncrementOutcomeCounterLocked(SceneFrameOutcomeKind outcome)
    {
        switch (outcome)
        {
            case SceneFrameOutcomeKind.Presented: _totalPresented++; break;
            case SceneFrameOutcomeKind.SkippedUnchanged: _totalSkipped++; break;
            case SceneFrameOutcomeKind.Superseded: _totalSuperseded++; break;
            case SceneFrameOutcomeKind.Canceled: _totalCanceled++; break;
            case SceneFrameOutcomeKind.DroppedInvalidPayload:
            case SceneFrameOutcomeKind.DroppedStaleGeneration:
            case SceneFrameOutcomeKind.DroppedResizeMismatch:
                _totalDropped++;
                break;
            case SceneFrameOutcomeKind.BusySlot: _totalBusyRejections++; break;
            case SceneFrameOutcomeKind.TimedOut: _totalTimeouts++; break;
            case SceneFrameOutcomeKind.Faulted: _totalFaults++; break;
        }
    }
}

internal enum SceneStallLevel
{
    None = 0,
    Warning250Ms = 1,
    Stalled1000Ms = 2,
    Critical2000Ms = 3
}

internal readonly record struct SceneStallProbeState(
    int Generation,
    long ActivePresentToken,
    int ActivePresentGeneration,
    long ActivePresentSequence,
    double ActivePresentAgeMilliseconds,
    bool WorkerRenderBusy,
    bool HasDeferredRenderBehindPresent,
    int ConsecutiveSharedBusyCount,
    int ConsecutivePresentBusyCount,
    D3D12BridgeSlotTelemetry[] BridgeSlots,
    D3D12CpuWaitSummary? WaitSummary);

internal readonly record struct SceneStallSnapshot(
    long Timestamp,
    SceneStallLevel Level,
    double ElapsedMilliseconds,
    int Generation,
    long PendingCameraRevision,
    long PresentedCameraRevision,
    SceneStallProbeState Probe,
    SceneFrameTimelineSnapshot Timeline)
{
    internal string FormatCompactSummary()
    {
        var sb = new StringBuilder(256);
        sb.Append($"Scene3D presentation stall ({Level}, {ElapsedMilliseconds:F0} ms): ");
        sb.Append($"gen={Generation}, pendingCamRev={PendingCameraRevision}, presentedCamRev={PresentedCameraRevision}, ");
        sb.Append($"activePresentToken={Probe.ActivePresentToken} (seq={Probe.ActivePresentSequence}, age={Probe.ActivePresentAgeMilliseconds:F0} ms), ");
        sb.Append($"workerBusy={Probe.WorkerRenderBusy}, deferredBehindPresent={Probe.HasDeferredRenderBehindPresent}, ");
        sb.Append($"sharedBusy={Probe.ConsecutiveSharedBusyCount}, presentBusy={Probe.ConsecutivePresentBusyCount}");
        if (Probe.BridgeSlots.Length > 0)
        {
            sb.Append(", bridge=[");
            for (int i = 0; i < Probe.BridgeSlots.Length; i++)
            {
                if (i > 0) sb.Append("; ");
                var slot = Probe.BridgeSlots[i];
                sb.Append($"s{slot.SlotIndex}:gen={slot.Generation}/seq={slot.Sequence}/loan={slot.ConsumerLoanActive}/r={slot.ReadyFence}/d={slot.DoneFence}/c={slot.CompletedFence}/age={slot.AgeMilliseconds:F0}ms");
                if (!string.IsNullOrEmpty(slot.BusyReason))
                {
                    sb.Append($"/busy={slot.BusyReason}");
                }
            }
            sb.Append(']');
        }
        return sb.ToString();
    }
}

internal sealed class ScenePresentStallMonitor : IDisposable
{
    internal const double ThresholdWarningMs = 250.0;
    internal const double ThresholdStalledMs = 1000.0;
    internal const double ThresholdCriticalMs = 2000.0;
    private const int PollIntervalMs = 125;

    private readonly object _lock = new();
    private readonly Func<long> _getTimestamp;
    private readonly long _frequency;
    private readonly Func<SceneStallProbeState> _probeProvider;
    private readonly SceneFrameTimelineRing _timeline;
    private readonly Action<SceneStallSnapshot>? _onSnapshot;
    private readonly SceneStallSnapshot[] _snapshotRing;
    private readonly Timer? _timer;
    private readonly bool _useBackgroundTimer;

    private int _snapshotWriteIndex;
    private int _snapshotCount;
    private int _activeEvaluations;
    private bool _disposed;
    private bool _timerArmed;
    private int _pendingGeneration;
    private long _pendingCameraRevision;
    private long _presentedCameraRevision;
    private long _pendingSinceTimestamp;
    private bool _hasActivePresent;
    private SceneStallLevel _reportedLevel;

    internal ScenePresentStallMonitor(
        SceneFrameTimelineRing timeline,
        Func<SceneStallProbeState> probeProvider,
        Func<long>? timestampProvider = null,
        long? timestampFrequency = null,
        bool enableBackgroundTimer = true,
        Action<SceneStallSnapshot>? onSnapshot = null,
        int snapshotHistoryCapacity = 32)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(probeProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(snapshotHistoryCapacity);
        _timeline = timeline;
        _probeProvider = probeProvider;
        _getTimestamp = timestampProvider ?? Stopwatch.GetTimestamp;
        _frequency = timestampFrequency is > 0 ? timestampFrequency.Value : Stopwatch.Frequency;
        _onSnapshot = onSnapshot;
        _snapshotRing = new SceneStallSnapshot[snapshotHistoryCapacity];
        _useBackgroundTimer = enableBackgroundTimer;
        if (enableBackgroundTimer)
        {
            _timer = new Timer(static state => ((ScenePresentStallMonitor)state!).OnTimerTick(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    internal SceneStallLevel CurrentReportedLevel
    {
        get
        {
            lock (_lock)
            {
                return _reportedLevel;
            }
        }
    }

    internal bool IsTimerArmed
    {
        get
        {
            lock (_lock)
            {
                return _timerArmed;
            }
        }
    }

    internal void NotifyPendingInput(int generation, long cameraRevision, long timestamp = 0)
    {
        long now = timestamp > 0 ? timestamp : _getTimestamp();
        lock (_lock)
        {
            if (_disposed) return;
            _pendingGeneration = generation;
            if (cameraRevision > _pendingCameraRevision)
            {
                bool wasIdle = _pendingCameraRevision <= _presentedCameraRevision && !_hasActivePresent;
                _pendingCameraRevision = cameraRevision;
                if (wasIdle || _pendingSinceTimestamp <= 0)
                {
                    _pendingSinceTimestamp = now;
                    _reportedLevel = SceneStallLevel.None;
                }
                ArmTimerLocked();
            }
        }
    }

    internal void NotifyPresentStarted(int generation, long cameraRevision, long timestamp = 0)
    {
        long now = timestamp > 0 ? timestamp : _getTimestamp();
        lock (_lock)
        {
            if (_disposed) return;
            _pendingGeneration = generation;
            _hasActivePresent = true;
            if (cameraRevision > _pendingCameraRevision)
            {
                _pendingCameraRevision = cameraRevision;
            }
            if (_pendingSinceTimestamp <= 0)
            {
                _pendingSinceTimestamp = now;
                _reportedLevel = SceneStallLevel.None;
            }
            ArmTimerLocked();
        }
    }

    internal void NotifyProgress(int generation, long presentedCameraRevision, bool stillHasPendingPresent = false, long timestamp = 0)
    {
        long now = timestamp > 0 ? timestamp : _getTimestamp();
        lock (_lock)
        {
            if (_disposed) return;
            _pendingGeneration = generation;
            if (presentedCameraRevision > _presentedCameraRevision)
            {
                _presentedCameraRevision = presentedCameraRevision;
            }
            _hasActivePresent = stillHasPendingPresent;
            _reportedLevel = SceneStallLevel.None;
            if (_pendingCameraRevision > _presentedCameraRevision || _hasActivePresent)
            {
                _pendingSinceTimestamp = now;
                ArmTimerLocked();
            }
            else
            {
                _pendingSinceTimestamp = 0;
                DisarmTimerLocked();
            }
        }
    }

    internal void Reset(int generation)
    {
        lock (_lock)
        {
            _pendingGeneration = generation;
            _pendingCameraRevision = _presentedCameraRevision;
            _pendingSinceTimestamp = 0;
            _hasActivePresent = false;
            _reportedLevel = SceneStallLevel.None;
            DisarmTimerLocked();
        }
    }

    internal SceneStallSnapshot? EvaluateNow()
    {
        long now = _getTimestamp();
        SceneStallLevel nextLevel;
        double elapsedMs;
        int generation;
        long pendingRev;
        long presentedRev;

        lock (_lock)
        {
            if (_disposed || _pendingSinceTimestamp <= 0)
            {
                return null;
            }

            bool hasPendingWork = _pendingCameraRevision > _presentedCameraRevision || _hasActivePresent;
            if (!hasPendingWork)
            {
                _pendingSinceTimestamp = 0;
                _reportedLevel = SceneStallLevel.None;
                DisarmTimerLocked();
                return null;
            }

            long elapsedTicks = now - _pendingSinceTimestamp;
            elapsedMs = elapsedTicks > 0 ? elapsedTicks * 1000.0 / _frequency : 0.0;
            nextLevel = ResolveStallLevel(elapsedMs);
            if (nextLevel <= _reportedLevel)
            {
                if (_reportedLevel >= SceneStallLevel.Critical2000Ms)
                {
                    DisarmTimerLocked();
                }
                return null;
            }

            _reportedLevel = nextLevel;
            if (nextLevel >= SceneStallLevel.Critical2000Ms)
            {
                DisarmTimerLocked();
            }
            generation = _pendingGeneration;
            pendingRev = _pendingCameraRevision;
            presentedRev = _presentedCameraRevision;
            _activeEvaluations++;
        }

        SceneStallSnapshot snapshot;
        try
        {
            SceneStallProbeState probe;
            try
            {
                probe = _probeProvider();
            }
            catch
            {
                probe = new SceneStallProbeState(generation, 0, 0, 0, 0, false, false, 0, 0, Array.Empty<D3D12BridgeSlotTelemetry>(), null);
            }

            snapshot = new SceneStallSnapshot(
                Timestamp: now,
                Level: nextLevel,
                ElapsedMilliseconds: elapsedMs,
                Generation: generation,
                PendingCameraRevision: pendingRev,
                PresentedCameraRevision: presentedRev,
                Probe: probe,
                Timeline: _timeline.CaptureSnapshot(maxEntries: 16));

            lock (_lock)
            {
                if (_disposed) return null;
                _snapshotRing[_snapshotWriteIndex] = snapshot;
                _snapshotWriteIndex = (_snapshotWriteIndex + 1) % _snapshotRing.Length;
                if (_snapshotCount < _snapshotRing.Length)
                {
                    _snapshotCount++;
                }
            }
        }
        finally
        {
            lock (_lock)
            {
                _activeEvaluations--;
                if (_disposed && _activeEvaluations == 0)
                {
                    Monitor.PulseAll(_lock);
                }
            }
        }

        if (nextLevel >= SceneStallLevel.Stalled1000Ms)
        {
            Logger.Warning(snapshot.FormatCompactSummary());
        }

        _onSnapshot?.Invoke(snapshot);
        return snapshot;
    }

    internal SceneStallSnapshot[] CaptureRecentSnapshots()
    {
        lock (_lock)
        {
            if (_snapshotCount == 0) return Array.Empty<SceneStallSnapshot>();
            var result = new SceneStallSnapshot[_snapshotCount];
            int start = _snapshotCount == _snapshotRing.Length ? _snapshotWriteIndex : 0;
            for (int i = 0; i < _snapshotCount; i++)
            {
                result[i] = _snapshotRing[(start + i) % _snapshotRing.Length];
            }
            return result;
        }
    }

    private static SceneStallLevel ResolveStallLevel(double elapsedMs)
    {
        if (elapsedMs >= ThresholdCriticalMs) return SceneStallLevel.Critical2000Ms;
        if (elapsedMs >= ThresholdStalledMs) return SceneStallLevel.Stalled1000Ms;
        if (elapsedMs >= ThresholdWarningMs) return SceneStallLevel.Warning250Ms;
        return SceneStallLevel.None;
    }

    private void OnTimerTick()
    {
        try
        {
            _ = EvaluateNow();
        }
        catch
        {
        }
    }

    private void ArmTimerLocked()
    {
        if (!_useBackgroundTimer || _timer == null || _disposed || _timerArmed)
        {
            return;
        }
        _timerArmed = true;
        try { _timer.Change(PollIntervalMs, PollIntervalMs); } catch (ObjectDisposedException) { }
    }

    private void DisarmTimerLocked()
    {
        if (!_useBackgroundTimer || _timer == null || !_timerArmed)
        {
            return;
        }
        _timerArmed = false;
        try { _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        bool waitForInFlight;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _timerArmed = false;
            waitForInFlight = _activeEvaluations > 0;
        }
        _timer?.Dispose();
        if (waitForInFlight)
        {
            lock (_lock)
            {
                while (_activeEvaluations > 0)
                {
                    Monitor.Wait(_lock);
                }
            }
        }
    }
}
