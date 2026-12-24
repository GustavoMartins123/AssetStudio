using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Caching;
using AssetStudio.Multimedia;
using AssetStudio.Storage;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services
{
    /// <summary>
    /// Codec, container, dimension, frame-rate, duration, and proxy-transcode inspection result for a VideoClip or raw video payload.
    /// Pure headless model with zero UI framework dependencies.
    /// </summary>
    public sealed class VideoCodecContainerInfo
    {
        public required string ContainerFormat { get; init; }
        public required string VideoCodec { get; init; }
        public required string RecommendedExtension { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int ProxyWidth { get; init; }
        public int ProxyHeight { get; init; }
        public double FrameRate { get; init; }
        public ulong FrameCount { get; init; }
        public double EstimatedDurationSeconds { get; init; }
        public long ByteSize { get; init; }
        public bool HasAudio { get; init; }
        public bool IsNativelySupportedByFFmpeg { get; init; }
        public bool RequiresProxyTranscode { get; init; }
    }

    /// <summary>
    /// Prepared file handle for a video preview session.
    /// <see cref="IsOwnedTempFile"/> is false when FFmpeg can read an existing uncompressed standalone file directly from disk with zero copy.
    /// </summary>
    public sealed class VideoPreviewPreparedFile
    {
        public VideoPreviewPreparedFile(string assetIdKey, string filePath, long byteSize, bool isOwnedTempFile, bool fromCache = false)
        {
            AssetIdKey = assetIdKey ?? string.Empty;
            FilePath = filePath ?? string.Empty;
            ByteSize = Math.Max(0L, byteSize);
            IsOwnedTempFile = isOwnedTempFile;
            FromCache = fromCache;
        }

        public string AssetIdKey { get; }
        public string FilePath { get; }
        public long ByteSize { get; }
        public bool IsOwnedTempFile { get; }
        public bool FromCache { get; }
    }

    /// <summary>
    /// Headless, UI-framework-free timeline tracker that keeps displayed video playback seconds locked to
    /// the frame actually painted on screen, prevents stale pre-seek frames from snapping the scrubber backward,
    /// handles both FFmpegMediaPlayer event orders (playback: PositionChanged-&gt;FrameReady; paused single-frame:
    /// FrameReady-&gt;PositionChanged), and works even when a container omits duration metadata.
    /// Delegates to the unified <see cref="MediaTimelineTracker"/>.
    /// </summary>
    public sealed class VideoPlaybackTimelineTracker
    {
        public const long DefaultSeekBarrierTimeoutMs = MediaTimelineTracker.DefaultSeekBarrierTimeoutMs;

        private readonly MediaTimelineTracker _tracker = new();

        public long DurationMs => _tracker.DurationMs;

        public bool HasPendingSeek => _tracker.HasPendingSeek;

        public void Reset(long durationMs = 0) => _tracker.Reset(durationMs);

        public void SetDurationMs(long durationMs) => _tracker.SetDurationMs(durationMs);

        public void OnMediaOpened(long durationMs) => _tracker.OnMediaOpened(durationMs);

        public long BeginSeek(long targetMs) => _tracker.BeginSeek(targetMs);

        public void MarkSeekBarrierReached(long seekGeneration, long nowTickMs) =>
            _tracker.MarkSeekBarrierReached(seekGeneration, nowTickMs);

        /// <summary>
        /// Handles <c>FFmpegMediaPlayer.PositionChanged</c> on the UI thread.
        /// During active playback (<paramref name="isPlaying"/> == true), <c>ProcessVideoPacket</c> fires
        /// <c>PositionChanged</c> immediately before <c>FrameReady</c>, so the timestamp is staged until the paired
        /// frame is actually painted. While paused/stopped (<c>ProcessSingleFrame</c>/<c>StepBackward</c>),
        /// <c>FrameReady</c> fires before <c>PositionChanged</c>, so the timestamp commits immediately.
        /// </summary>
        public bool OnPositionChangedFromPlayer(
            double positionMs,
            bool isPlaying,
            out long effectivePositionMs) =>
            _tracker.OnPositionChangedFromPlayer(positionMs, isPlaying, out effectivePositionMs);

        /// <summary>
        /// Handles <c>FFmpegMediaPlayer.FrameReady</c> on the UI thread immediately after the frame is painted.
        /// Commits the staged timestamp (or fallback PTS) unless a seek barrier is still draining stale pre-seek frames.
        /// </summary>
        public bool OnFramePresented(
            double fallbackPositionMs,
            out long effectivePositionMs) =>
            _tracker.OnFramePresented(fallbackPositionMs, out effectivePositionMs);

        public long GetEffectivePositionMs(double fallbackPlayerPositionMs, long nowTickMs) =>
            _tracker.GetEffectivePositionMs(fallbackPlayerPositionMs, nowTickMs);
    }

    /// <summary>
    /// Dedicated background teardown queue for <see cref="FFmpegMediaPlayer"/> and arbitrary disposable video backends.
    /// Never blocks the UI thread, breaks the 1000ms <c>FFmpegMediaPlayer.Stop()</c> self-deadlock by cancelling and joining
    /// <c>_playbackThread</c> outside <c>player._lock</c>, isolates exceptions, and deletes temp files only after the native
    /// file handle is closed.
    /// </summary>
    public sealed class VideoPlayerTeardownQueue : IDisposable
    {
        public const int DefaultPlaybackThreadJoinTimeoutMs = 250;
        public const int DefaultTeardownTimeoutMs = 1500;

        private sealed class ReusableTeardownExecutor
        {
            private readonly object _sync = new();
            private readonly Thread _thread;
            private Action? _pendingAction;
            private ManualResetEventSlim? _pendingDoneGate;
            private bool _hasWork;
            private bool _abandoned;

            public ReusableTeardownExecutor()
            {
                _thread = new Thread(RunLoop)
                {
                    Name = "AssetStudio.VideoTeardownAction",
                    IsBackground = true
                };
                _thread.Start();
            }

            public void Dispatch(Action action, ManualResetEventSlim doneGate)
            {
                lock (_sync)
                {
                    _pendingAction = action;
                    _pendingDoneGate = doneGate;
                    _hasWork = true;
                    Monitor.Pulse(_sync);
                }
            }

            public void Abandon()
            {
                lock (_sync)
                {
                    _abandoned = true;
                    _pendingAction = null;
                    _pendingDoneGate = null;
                    Monitor.PulseAll(_sync);
                }
            }

            private void RunLoop()
            {
                while (true)
                {
                    Action? action;
                    ManualResetEventSlim? doneGate;
                    lock (_sync)
                    {
                        while (!_hasWork && !_abandoned)
                        {
                            Monitor.Wait(_sync);
                        }

                        if (_abandoned)
                        {
                            return;
                        }

                        action = _pendingAction;
                        doneGate = _pendingDoneGate;
                        _pendingAction = null;
                        _pendingDoneGate = null;
                        _hasWork = false;
                    }

                    try
                    {
                        action?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"Suppressed exception in video teardown action: {ex.Message}");
                    }
                    finally
                    {
                        try
                        {
                            doneGate?.Set();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                }
            }
        }

        private sealed record PostDisposeWorkItem(
            Action TeardownAction,
            Action? OnCompleted,
            int TimeoutMs,
            TaskCompletionSource Completion);

        private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>());
        private readonly ConcurrentQueue<PostDisposeWorkItem> _postDisposeQueue = new();
        private readonly object _executorLock = new();
        private readonly object _postDisposeLock = new();
        private readonly TaskCompletionSource _workerExitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _workerThread;
        private ReusableTeardownExecutor? _executor;
        private Task? _postDisposePumpTask;
        private int _postDisposePumpRunning;
        private int _pendingCount;
        private int _completedCount;
        private int _disposed;
        private int _queueDisposed;

        public VideoPlayerTeardownQueue(string workerName = "AssetStudio.VideoPlayerTeardown")
        {
            _workerThread = new Thread(ProcessQueueLoop)
            {
                Name = workerName,
                IsBackground = true
            };
            _workerThread.Start();
        }

        public int PendingCount => Volatile.Read(ref _pendingCount);
        public int CompletedCount => Volatile.Read(ref _completedCount);

        public Task EnqueueTeardownAsync(
            Action teardownAction,
            Action? onCompleted = null,
            int timeoutMs = DefaultTeardownTimeoutMs)
        {
            ArgumentNullException.ThrowIfNull(teardownAction);

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Volatile.Read(ref _disposed) != 0)
            {
                SchedulePostDisposeFallback(teardownAction, onCompleted, timeoutMs, tcs);
                return tcs.Task;
            }

            Interlocked.Increment(ref _pendingCount);
            try
            {
                if (_queue.IsAddingCompleted)
                {
                    Interlocked.Decrement(ref _pendingCount);
                    SchedulePostDisposeFallback(teardownAction, onCompleted, timeoutMs, tcs);
                    return tcs.Task;
                }

                _queue.Add(() =>
                {
                    try
                    {
                        ExecuteIsolated(teardownAction, onCompleted, timeoutMs, tcs);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _pendingCount);
                        Interlocked.Increment(ref _completedCount);
                    }
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                Interlocked.Decrement(ref _pendingCount);
                SchedulePostDisposeFallback(teardownAction, onCompleted, timeoutMs, tcs);
            }

            return tcs.Task;
        }

        private void SchedulePostDisposeFallback(
            Action teardownAction,
            Action? onCompleted,
            int timeoutMs,
            TaskCompletionSource tcs)
        {
            _postDisposeQueue.Enqueue(new PostDisposeWorkItem(teardownAction, onCompleted, timeoutMs, tcs));
            lock (_postDisposeLock)
            {
                if (_postDisposePumpRunning == 0)
                {
                    _postDisposePumpRunning = 1;
                    var pumpTask = Task.Run(DrainPostDisposeQueueAsync);
                    _postDisposePumpTask = pumpTask;
                    AsyncTaskObserver.Observe(pumpTask, "VideoPlayerTeardownQueue.PostDisposeTeardown");
                }
            }
        }

        private async Task DrainPostDisposeQueueAsync()
        {
            try
            {
                while (true)
                {
                    while (_postDisposeQueue.TryDequeue(out var item))
                    {
                        await ExecutePostDisposeIsolatedAsync(item).ConfigureAwait(false);
                    }

                    lock (_postDisposeLock)
                    {
                        if (_postDisposeQueue.IsEmpty)
                        {
                            _postDisposePumpRunning = 0;
                            _postDisposePumpTask = null;
                            return;
                        }
                    }
                }
            }
            catch
            {
                lock (_postDisposeLock)
                {
                    if (_postDisposeQueue.IsEmpty)
                    {
                        _postDisposePumpRunning = 0;
                        _postDisposePumpTask = null;
                    }
                    else
                    {
                        var pumpTask = Task.Run(DrainPostDisposeQueueAsync);
                        _postDisposePumpTask = pumpTask;
                        AsyncTaskObserver.Observe(pumpTask, "VideoPlayerTeardownQueue.PostDisposeTeardown");
                    }
                }

                throw;
            }
        }

        private static async Task ExecutePostDisposeIsolatedAsync(PostDisposeWorkItem item)
        {
            try
            {
                if (item.TimeoutMs > 0)
                {
                    var workTask = Task.Run(() =>
                    {
                        try
                        {
                            item.TeardownAction();
                        }
                        catch (Exception ex)
                        {
                            Logger.Debug($"Suppressed exception in video teardown action: {ex.Message}");
                        }
                    });

                    using var delayCts = new CancellationTokenSource();
                    var delayTask = Task.Delay(item.TimeoutMs, delayCts.Token);
                    var finished = await Task.WhenAny(workTask, delayTask).ConfigureAwait(false);
                    if (ReferenceEquals(finished, workTask))
                    {
                        delayCts.Cancel();
                    }
                    else
                    {
                        Logger.Warning($"Video teardown action exceeded {item.TimeoutMs}ms timeout; continuing post-dispose drain.");
                        AsyncTaskObserver.Observe(workTask, "VideoPlayerTeardownQueue.PostDisposeAbandoned");
                    }
                }
                else
                {
                    item.TeardownAction();
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Unexpected exception in video teardown wrapper: {ex.Message}");
            }
            finally
            {
                try
                {
                    item.OnCompleted?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Unexpected exception in video teardown completion callback: {ex.Message}");
                }

                item.Completion.TrySetResult();
            }
        }

        private void ExecuteIsolated(
            Action teardownAction,
            Action? onCompleted,
            int timeoutMs,
            TaskCompletionSource tcs)
        {
            try
            {
                if (timeoutMs > 0)
                {
                    ReusableTeardownExecutor executor;
                    lock (_executorLock)
                    {
                        executor = _executor ??= new ReusableTeardownExecutor();
                    }

                    using var doneGate = new ManualResetEventSlim(false);
                    executor.Dispatch(teardownAction, doneGate);
                    if (!doneGate.Wait(timeoutMs))
                    {
                        Logger.Warning($"Video teardown action exceeded {timeoutMs}ms timeout; abandoning hung executor thread.");
                        lock (_executorLock)
                        {
                            if (ReferenceEquals(_executor, executor))
                            {
                                _executor = null;
                            }
                        }

                        executor.Abandon();
                    }
                }
                else
                {
                    teardownAction();
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Unexpected exception in video teardown wrapper: {ex.Message}");
            }
            finally
            {
                try
                {
                    onCompleted?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Unexpected exception in video teardown completion callback: {ex.Message}");
                }

                tcs.TrySetResult();
            }
        }

        private void ProcessQueueLoop()
        {
            try
            {
                foreach (var workItem in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        workItem();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Unexpected exception in video teardown queue item: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is not ObjectDisposedException and not InvalidOperationException)
            {
                Logger.Warning($"Video teardown queue loop exited unexpectedly: {ex.Message}");
            }
            finally
            {
                ReusableTeardownExecutor? executor;
                lock (_executorLock)
                {
                    executor = _executor;
                    _executor = null;
                }

                executor?.Abandon();
                if (Volatile.Read(ref _disposed) != 0 && Interlocked.Exchange(ref _queueDisposed, 1) == 0)
                {
                    try
                    {
                        _queue.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                _workerExitedTcs.TrySetResult();
            }
        }

        public async Task DrainAndDisposeAsync(CancellationToken cancellationToken = default)
        {
            Dispose();
            await _workerExitedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                Task? pumpTask;
                lock (_postDisposeLock)
                {
                    pumpTask = _postDisposePumpTask;
                }

                if (pumpTask == null)
                {
                    break;
                }

                await pumpTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _queue.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }

            if (_workerExitedTcs.Task.IsCompleted && Interlocked.Exchange(ref _queueDisposed, 1) == 0)
            {
                try
                {
                    _queue.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>
    /// Headless coordinator for VideoClip preview preparation, rapid sequential switching, cancellation,
    /// in-flight task coalescing, and bounded LRU temp-file reuse.
    /// </summary>
    public sealed class VideoPreviewSessionCoordinator : IDisposable
    {
        public const int DefaultMaxCachedTempFiles = 2;
        public const long DefaultMaxCachedTempBytes = 256L * 1024L * 1024L;
        public const int DefaultTempDeleteAttempts = 12;
        public const int DefaultTempDeleteRetryDelayMs = 60;

        private sealed class CachedTempEntry
        {
            public required string AssetIdKey { get; init; }
            public required string FilePath { get; init; }
            public required long ByteSize { get; init; }
            public required bool IsOwnedTempFile { get; init; }
            public long LastAccessOrder { get; set; }
            public bool IsInUse { get; set; }
        }

        private sealed class InFlightPreparation
        {
            public required string AssetIdKey { get; init; }
            public required long SessionId { get; init; }
            public required CancellationTokenSource Cts { get; init; }
            public required Task<VideoPreviewPreparedFile?> Task { get; init; }
            public int ActiveWaiterCount;
        }

        private readonly object _gate = new();
        private readonly Dictionary<string, CachedTempEntry> _cachedFiles = new(StringComparer.Ordinal);
        private readonly string _tempDirectory;
        private readonly int _maxCachedTempFiles;
        private readonly long _maxCachedTempBytes;
        private readonly VideoPlayerTeardownQueue _teardownQueue;
        private readonly bool _ownsTeardownQueue;

        private InFlightPreparation? _inFlight;
        private long _cachedTempBytes;
        private long _sessionId;
        private long _cancelledSessionCount;
        private long _accessCounter;
        private int _disposed;

        public VideoPreviewSessionCoordinator(
            string? tempDirectory = null,
            int maxCachedTempFiles = DefaultMaxCachedTempFiles,
            VideoPlayerTeardownQueue? teardownQueue = null)
            : this(tempDirectory, maxCachedTempFiles, teardownQueue, DefaultMaxCachedTempBytes)
        {
        }

        public VideoPreviewSessionCoordinator(
            string? tempDirectory,
            int maxCachedTempFiles,
            VideoPlayerTeardownQueue? teardownQueue,
            long maxCachedTempBytes)
        {
            _tempDirectory = !string.IsNullOrWhiteSpace(tempDirectory)
                ? tempDirectory
                : VideoPreviewService.GetDefaultTempDirectory();
            _maxCachedTempFiles = Math.Max(0, maxCachedTempFiles);
            _maxCachedTempBytes = Math.Max(0L, maxCachedTempBytes);
            _teardownQueue = teardownQueue ?? new VideoPlayerTeardownQueue();
            _ownsTeardownQueue = teardownQueue == null;
        }

        public long CurrentSessionId => Interlocked.Read(ref _sessionId);
        public long CancelledSessionCount => Interlocked.Read(ref _cancelledSessionCount);
        public string TempDirectory => _tempDirectory;
        public long MaxCachedTempBytes => _maxCachedTempBytes;
        public VideoPlayerTeardownQueue TeardownQueue => _teardownQueue;

        public int CachedTempFileCount
        {
            get
            {
                lock (_gate)
                {
                    return _cachedFiles.Count;
                }
            }
        }

        public long CachedTempBytes
        {
            get
            {
                lock (_gate)
                {
                    return _cachedTempBytes;
                }
            }
        }

        /// <summary>
        /// Begins a new video preview session for <paramref name="assetIdKey"/>, immediately cancelling any in-flight preparation
        /// for a previous session.
        /// </summary>
        private static void SetEntryInUse(CachedTempEntry entry, bool inUse)
        {
            if (entry.IsInUse == inUse)
            {
                return;
            }

            entry.IsInUse = inUse;
            if (string.IsNullOrEmpty(entry.FilePath))
            {
                return;
            }

            if (inUse)
            {
                VideoPreviewService.MarkTempPathActive(entry.FilePath);
            }
            else
            {
                VideoPreviewService.UnmarkTempPathActive(entry.FilePath);
            }
        }

        public long BeginSession(string? assetIdKey = null)
        {
            CancellationTokenSource? previousCts = null;
            long newSessionId;

            lock (_gate)
            {
                newSessionId = Interlocked.Increment(ref _sessionId);
                if (_inFlight != null)
                {
                    previousCts = _inFlight.Cts;
                    _inFlight = null;
                    Interlocked.Increment(ref _cancelledSessionCount);
                }

                foreach (var entry in _cachedFiles.Values)
                {
                    bool active = !string.IsNullOrEmpty(assetIdKey)
                        && string.Equals(entry.AssetIdKey, assetIdKey, StringComparison.Ordinal);
                    SetEntryInUse(entry, active);
                }
            }

            TryCancelQuietly(previousCts);
            return newSessionId;
        }

        /// <summary>
        /// Cancels any in-flight preparation without advancing the session ID (e.g. user pressed Stop during preparation).
        /// </summary>
        public void CancelInFlightPreparation()
        {
            CancellationTokenSource? previousCts = null;
            lock (_gate)
            {
                if (_inFlight != null)
                {
                    previousCts = _inFlight.Cts;
                    _inFlight = null;
                    Interlocked.Increment(ref _cancelledSessionCount);
                }
            }

            TryCancelQuietly(previousCts);
        }

        public bool IsSessionCurrent(long sessionId)
        {
            return sessionId == Interlocked.Read(ref _sessionId);
        }

        /// <summary>
        /// Prepares or reuses the preview file for <paramref name="assetIdKey"/> under <paramref name="sessionId"/>.
        /// Concurrent callers for the SAME <c>(assetIdKey, sessionId)</c> coalesce onto the single in-flight task
        /// instead of cancelling and restarting the extraction.
        /// </summary>
        public Task<VideoPreviewPreparedFile?> PrepareOrReuseFileAsync(
            string assetIdKey,
            long sessionId,
            Func<CancellationToken, VideoPreviewPreparedFile?> prepareWorker)
        {
            return PrepareOrReuseFileAsync(
                assetIdKey,
                sessionId,
                prepareWorker,
                ExecutionContextToken.Empty,
                readCurrentContext: null,
                sourceFilePath: null,
                operationScope: null,
                externalCancellationToken: default);
        }

        public async Task<VideoPreviewPreparedFile?> PrepareOrReuseFileAsync(
            string assetIdKey,
            long sessionId,
            Func<CancellationToken, VideoPreviewPreparedFile?> prepareWorker,
            ExecutionContextToken executionContext,
            Func<ExecutionContextToken>? readCurrentContext = null,
            string? sourceFilePath = null,
            OperationScope? operationScope = null,
            CancellationToken externalCancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(prepareWorker);
            if (string.IsNullOrEmpty(assetIdKey) || Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            if (!IsExecutionContextCurrent(executionContext, readCurrentContext, externalCancellationToken))
            {
                return null;
            }

            // Snapshot cached entry metadata under lock, then validate on disk outside _gate.
            CachedTempEntry? cachedSnapshot;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || sessionId != Interlocked.Read(ref _sessionId))
                {
                    return null;
                }

                _cachedFiles.TryGetValue(assetIdKey, out cachedSnapshot);
            }

            if (cachedSnapshot != null)
            {
                var isValidOnDisk = IsPreparedFileValidOnDisk(cachedSnapshot.FilePath, cachedSnapshot.ByteSize);
                if (!IsExecutionContextCurrent(executionContext, readCurrentContext, externalCancellationToken))
                {
                    return null;
                }

                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || sessionId != Interlocked.Read(ref _sessionId))
                    {
                        return null;
                    }

                    if (_cachedFiles.TryGetValue(assetIdKey, out var currentCached)
                        && ReferenceEquals(currentCached, cachedSnapshot))
                    {
                        if (isValidOnDisk)
                        {
                            currentCached.LastAccessOrder = ++_accessCounter;
                            SetEntryInUse(currentCached, true);
                            return new VideoPreviewPreparedFile(
                                currentCached.AssetIdKey,
                                currentCached.FilePath,
                                currentCached.ByteSize,
                                currentCached.IsOwnedTempFile,
                                fromCache: true);
                        }

                        if (_cachedFiles.Remove(assetIdKey, out var removedEntry))
                        {
                            SetEntryInUse(removedEntry, false);
                            _cachedTempBytes = Math.Max(0L, _cachedTempBytes - removedEntry.ByteSize);
                        }
                    }
                }
            }

            // Coalesce onto matching in-flight preparation, or install a new TCS slot and launch Task.Run outside _gate.
            InFlightPreparation flight;
            Task<VideoPreviewPreparedFile?> taskToAwait;
            CancellationTokenSource? ownedCts = null;
            CancellationTokenSource? supersededInFlightCts = null;
            TaskCompletionSource<VideoPreviewPreparedFile?>? ownedTcs = null;

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0
                    || sessionId != Interlocked.Read(ref _sessionId)
                    || !IsExecutionContextCurrent(executionContext, readCurrentContext, externalCancellationToken))
                {
                    return null;
                }

                if (_inFlight != null
                    && _inFlight.SessionId == sessionId
                    && string.Equals(_inFlight.AssetIdKey, assetIdKey, StringComparison.Ordinal)
                    && !_inFlight.Cts.IsCancellationRequested)
                {
                    flight = _inFlight;
                    flight.ActiveWaiterCount++;
                    taskToAwait = flight.Task;
                }
                else
                {
                    if (_inFlight != null)
                    {
                        supersededInFlightCts = _inFlight.Cts;
                        Interlocked.Increment(ref _cancelledSessionCount);
                        _inFlight = null;
                    }

                    ownedCts = new CancellationTokenSource();
                    ownedTcs = new TaskCompletionSource<VideoPreviewPreparedFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    taskToAwait = ownedTcs.Task;
                    flight = new InFlightPreparation
                    {
                        AssetIdKey = assetIdKey,
                        SessionId = sessionId,
                        Cts = ownedCts,
                        Task = taskToAwait,
                        ActiveWaiterCount = 1
                    };
                    _inFlight = flight;
                }
            }

            TryCancelQuietly(supersededInFlightCts);

            if (ownedCts != null && ownedTcs != null)
            {
                var runCts = ownedCts;
                var runTcs = ownedTcs;
                var runToken = runCts.Token;
                var launchTask = Task.Run(async () =>
                {
                    IDisposable? readLease = null;
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(sourceFilePath))
                        {
                            readLease = await ResourceAccessCoordinator.Shared
                                .AcquireReadAsync(ResourceAccessCoordinator.FileKey(sourceFilePath), runToken)
                                .ConfigureAwait(false);
                        }

                        var prepared = RunPreparationWorker(
                            assetIdKey,
                            sessionId,
                            prepareWorker,
                            runToken,
                            executionContext,
                            readCurrentContext,
                            operationScope);
                        runTcs.TrySetResult(prepared);
                    }
                    catch (OperationCanceledException)
                    {
                        runTcs.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        runTcs.TrySetException(ex);
                    }
                    finally
                    {
                        readLease?.Dispose();
                        lock (_gate)
                        {
                            if (_inFlight != null && ReferenceEquals(_inFlight.Cts, runCts))
                            {
                                _inFlight = null;
                            }
                        }

                        try
                        {
                            runCts.Dispose();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                });
                AsyncTaskObserver.Observe(launchTask, "VideoPreviewSessionCoordinator.PrepareOrReuseFile");
            }

            bool waiterActive = true;
            try
            {
                return externalCancellationToken.CanBeCanceled
                    ? await taskToAwait.WaitAsync(externalCancellationToken).ConfigureAwait(false)
                    : await taskToAwait.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                CancellationTokenSource? ctsToCancel = null;
                lock (_gate)
                {
                    if (waiterActive)
                    {
                        waiterActive = false;
                        flight.ActiveWaiterCount--;
                        if (flight.ActiveWaiterCount <= 0)
                        {
                            if (ReferenceEquals(_inFlight, flight))
                            {
                                _inFlight = null;
                                Interlocked.Increment(ref _cancelledSessionCount);
                            }

                            ctsToCancel = flight.Cts;
                        }
                    }
                }

                TryCancelQuietly(ctsToCancel);
                return null;
            }
            finally
            {
                if (waiterActive)
                {
                    lock (_gate)
                    {
                        waiterActive = false;
                        flight.ActiveWaiterCount--;
                    }
                }
            }
        }

        private VideoPreviewPreparedFile? RunPreparationWorker(
            string assetIdKey,
            long sessionId,
            Func<CancellationToken, VideoPreviewPreparedFile?> prepareWorker,
            CancellationToken token,
            ExecutionContextToken executionContext,
            Func<ExecutionContextToken>? readCurrentContext,
            OperationScope? operationScope)
        {
            VideoPreviewPreparedFile? prepared = null;
            try
            {
                token.ThrowIfCancellationRequested();
                if (!IsSessionCurrent(sessionId) || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                {
                    return null;
                }

                prepared = prepareWorker(token);
                if (prepared == null)
                {
                    return null;
                }

                if (prepared.IsOwnedTempFile)
                {
                    MediaTempFiles.TrackTempPath(prepared.FilePath);
                }

                if (token.IsCancellationRequested
                    || !IsSessionCurrent(sessionId)
                    || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                {
                    if (prepared.IsOwnedTempFile)
                    {
                        MediaTempFiles.TryDeleteImmediatelyOrSchedule(prepared.FilePath, DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                    }
                    return null;
                }

                List<string>? evictedPaths = null;
                var committedToCache = false;
                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) != 0
                        || token.IsCancellationRequested
                        || sessionId != Interlocked.Read(ref _sessionId)
                        || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                    {
                        if (prepared.IsOwnedTempFile)
                        {
                            MediaTempFiles.TryDeleteImmediatelyOrSchedule(prepared.FilePath, DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                        }
                        return null;
                    }

                    if (_maxCachedTempFiles > 0)
                    {
                        if (_cachedFiles.TryGetValue(assetIdKey, out var previousEntry))
                        {
                            SetEntryInUse(previousEntry, false);
                            _cachedTempBytes = Math.Max(0L, _cachedTempBytes - previousEntry.ByteSize);
                            if (previousEntry.IsOwnedTempFile
                                && !string.IsNullOrEmpty(previousEntry.FilePath)
                                && !string.Equals(previousEntry.FilePath, prepared.FilePath, StringComparison.OrdinalIgnoreCase))
                            {
                                (evictedPaths ??= new List<string>(2)).Add(previousEntry.FilePath);
                            }
                        }

                        var newEntry = new CachedTempEntry
                        {
                            AssetIdKey = assetIdKey,
                            FilePath = prepared.FilePath,
                            ByteSize = prepared.ByteSize,
                            IsOwnedTempFile = prepared.IsOwnedTempFile,
                            LastAccessOrder = ++_accessCounter,
                            IsInUse = false
                        };
                        _cachedFiles[assetIdKey] = newEntry;
                        SetEntryInUse(newEntry, true);
                        _cachedTempBytes += prepared.ByteSize;
                        committedToCache = true;

                        var overflow = CollectEvictedTempFilesLocked(protectedAssetIdKey: assetIdKey);
                        if (overflow != null)
                        {
                            (evictedPaths ??= new List<string>(overflow.Count)).AddRange(overflow);
                        }
                    }
                }

                if (operationScope != null && prepared.IsOwnedTempFile && !operationScope.IsDisposed)
                {
                    var ownedPath = prepared.FilePath;
                    try
                    {
                        operationScope.TrackCleanup(() =>
                        {
                            if (!committedToCache || !IsTempPathStillInUse(assetIdKey, ownedPath))
                            {
                                MediaTempFiles.TryDeleteImmediatelyOrSchedule(ownedPath, DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                            }
                        });
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                if (evictedPaths != null)
                {
                    for (int i = 0; i < evictedPaths.Count; i++)
                    {
                        MediaTempFiles.TryDeleteImmediatelyOrSchedule(evictedPaths[i], DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                    }
                }

                return prepared;
            }
            catch (OperationCanceledException)
            {
                if (prepared is { IsOwnedTempFile: true })
                {
                    MediaTempFiles.TryDeleteImmediatelyOrSchedule(prepared.FilePath, DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                }
                return null;
            }
            catch
            {
                if (prepared is { IsOwnedTempFile: true })
                {
                    MediaTempFiles.TryDeleteImmediatelyOrSchedule(prepared.FilePath, DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                }
                throw;
            }
        }

        private bool IsTempPathStillInUse(string assetIdKey, string filePath)
        {
            lock (_gate)
            {
                return _cachedFiles.TryGetValue(assetIdKey, out var entry)
                    && entry.IsInUse
                    && string.Equals(entry.FilePath, filePath, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static bool IsExecutionContextCurrent(
            ExecutionContextToken executionContext,
            Func<ExecutionContextToken>? readCurrentContext,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            if (readCurrentContext == null || executionContext.IsEmpty)
            {
                return true;
            }

            return executionContext.HasTab
                ? ExecutionContextValidator.IsTabCurrent(executionContext, readCurrentContext, cancellationToken)
                : ExecutionContextValidator.IsSessionCurrent(executionContext, readCurrentContext, cancellationToken);
        }

        /// <summary>
        /// Marks the file for <paramref name="assetIdKey"/> as no longer actively open by the player.
        /// Call this from the background teardown completion callback AFTER the player has closed its file handle.
        /// If <paramref name="deleteImmediately"/> is true (or cache capacity is 0), deletes the owned temp file immediately.
        /// </summary>
        public void NotifyPlayerReleasedFile(string? assetIdKey, string? filePath, bool deleteImmediately = false)
        {
            List<string>? pathsToDelete = null;
            lock (_gate)
            {
                if (!string.IsNullOrEmpty(assetIdKey) && _cachedFiles.TryGetValue(assetIdKey, out var entry))
                {
                    SetEntryInUse(entry, false);
                    if (deleteImmediately || _maxCachedTempFiles <= 0 || Volatile.Read(ref _disposed) != 0)
                    {
                        _cachedFiles.Remove(assetIdKey);
                        _cachedTempBytes = Math.Max(0L, _cachedTempBytes - entry.ByteSize);
                        if (entry.IsOwnedTempFile && !string.IsNullOrEmpty(entry.FilePath))
                        {
                            (pathsToDelete ??= new List<string>(2)).Add(entry.FilePath);
                        }
                    }
                    else
                    {
                        pathsToDelete = CollectEvictedTempFilesLocked(protectedAssetIdKey: null);
                    }
                }
                else if (!string.IsNullOrEmpty(filePath) && (deleteImmediately || _maxCachedTempFiles <= 0 || Volatile.Read(ref _disposed) != 0))
                {
                    (pathsToDelete ??= new List<string>(1)).Add(filePath);
                }
            }

            if (pathsToDelete != null)
            {
                for (int i = 0; i < pathsToDelete.Count; i++)
                {
                    MediaTempFiles.TryDeleteImmediatelyOrSchedule(pathsToDelete[i], DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                }
            }
        }

        /// <summary>
        /// Cancels any active session and schedules deletion of all cached temp files.
        /// </summary>
        public void ResetAndClearCache()
        {
            CancellationTokenSource? previousCts = null;
            List<string>? pathsToDelete = null;

            lock (_gate)
            {
                Interlocked.Increment(ref _sessionId);
                if (_inFlight != null)
                {
                    previousCts = _inFlight.Cts;
                    _inFlight = null;
                    Interlocked.Increment(ref _cancelledSessionCount);
                }

                if (_cachedFiles.Count > 0)
                {
                    pathsToDelete = new List<string>(_cachedFiles.Count);
                    foreach (var entry in _cachedFiles.Values)
                    {
                        SetEntryInUse(entry, false);
                        if (entry.IsOwnedTempFile && !string.IsNullOrEmpty(entry.FilePath))
                        {
                            pathsToDelete.Add(entry.FilePath);
                        }
                    }
                    _cachedFiles.Clear();
                }

                _cachedTempBytes = 0L;
            }

            TryCancelQuietly(previousCts);

            if (pathsToDelete != null)
            {
                for (int i = 0; i < pathsToDelete.Count; i++)
                {
                    MediaTempFiles.TryDeleteImmediatelyOrSchedule(pathsToDelete[i], DefaultTempDeleteAttempts, DefaultTempDeleteRetryDelayMs);
                }
            }

            VideoPreviewService.ClearThumbnailCache();
        }

        private List<string>? CollectEvictedTempFilesLocked(string? protectedAssetIdKey)
        {
            bool overCount = _cachedFiles.Count > _maxCachedTempFiles;
            bool overBytes = _maxCachedTempBytes >= 0 && _cachedTempBytes > _maxCachedTempBytes;
            if (!overCount && !overBytes)
            {
                return null;
            }

            var candidates = new List<CachedTempEntry>(_cachedFiles.Count);
            foreach (var entry in _cachedFiles.Values)
            {
                if (entry.IsInUse)
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(protectedAssetIdKey)
                    && string.Equals(entry.AssetIdKey, protectedAssetIdKey, StringComparison.Ordinal))
                {
                    continue;
                }
                candidates.Add(entry);
            }

            candidates.Sort(static (a, b) => a.LastAccessOrder.CompareTo(b.LastAccessOrder));

            List<string>? evicted = null;
            int index = 0;
            while ((_cachedFiles.Count > _maxCachedTempFiles || _cachedTempBytes > _maxCachedTempBytes)
                   && index < candidates.Count)
            {
                var victim = candidates[index++];
                if (_cachedFiles.Remove(victim.AssetIdKey))
                {
                    _cachedTempBytes = Math.Max(0L, _cachedTempBytes - victim.ByteSize);
                    if (victim.IsOwnedTempFile && !string.IsNullOrEmpty(victim.FilePath))
                    {
                        (evicted ??= new List<string>()).Add(victim.FilePath);
                    }
                }
            }

            return evicted;
        }

        private static bool IsPreparedFileValidOnDisk(string? filePath, long expectedSize)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return false;
            }

            try
            {
                var info = new FileInfo(filePath);
                return info.Exists && info.Length > 0 && (expectedSize <= 0 || info.Length == expectedSize);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        private static void TryCancelQuietly(CancellationTokenSource? cts)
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
                Logger.Debug($"Video session cancellation callback faulted: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ResetAndClearCache();
            if (_ownsTeardownQueue)
            {
                _teardownQueue.Dispose();
            }
        }
    }

    /// <summary>
    /// Stateless helper routines for VideoClip preview: codec/container/proxy inspection, cancellable chunked stream extraction,
    /// <see cref="DecompressedBundleCache"/> resource fallback, and <see cref="FFmpegMediaPlayer"/> deadlock-free teardown.
    /// </summary>
    public static class VideoPreviewService
    {
        public const int ExtractionChunkBufferSize = 1024 * 1024; // 1 MiB chunks for fast I/O + responsive sub-2ms cancellation
        public const long DefaultThumbnailCacheMaxBytes = 64L * 1024L * 1024L;
        public const string TempVideoFilePrefix = "temp_video_";

        private readonly record struct ThumbnailCacheKey(
            string FilePath,
            long FileLength,
            long LastWriteUtcTicks,
            long PositionMs,
            int MaxWidth,
            int MaxHeight);

        private sealed class ThumbnailCacheKeyComparer : IEqualityComparer<ThumbnailCacheKey>
        {
            private static readonly StringComparer PathComparer =
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

            public static readonly ThumbnailCacheKeyComparer Instance = new();

            public bool Equals(ThumbnailCacheKey x, ThumbnailCacheKey y)
            {
                return x.FileLength == y.FileLength
                    && x.LastWriteUtcTicks == y.LastWriteUtcTicks
                    && x.PositionMs == y.PositionMs
                    && x.MaxWidth == y.MaxWidth
                    && x.MaxHeight == y.MaxHeight
                    && PathComparer.Equals(x.FilePath, y.FilePath);
            }

            public int GetHashCode(ThumbnailCacheKey obj)
            {
                var hash = new HashCode();
                hash.Add(obj.FilePath, PathComparer);
                hash.Add(obj.FileLength);
                hash.Add(obj.LastWriteUtcTicks);
                hash.Add(obj.PositionMs);
                hash.Add(obj.MaxWidth);
                hash.Add(obj.MaxHeight);
                return hash.ToHashCode();
            }
        }

        private sealed class CachedThumbnailEntry
        {
            public required byte[] Buffer { get; init; }
            public required int Width { get; init; }
            public required int Height { get; init; }
            public required int Stride { get; init; }
            public required int ByteLength { get; init; }
            public required double TimestampSeconds { get; init; }
            public required VideoThumbnailMetadata Metadata { get; init; }
            public LinkedListNode<ThumbnailCacheKey>? Node { get; set; }
        }

        private sealed class VideoThumbnailCache : IDisposable
        {
            private readonly object _gate = new();
            private readonly Dictionary<ThumbnailCacheKey, CachedThumbnailEntry> _entries = new(ThumbnailCacheKeyComparer.Instance);
            private readonly LinkedList<ThumbnailCacheKey> _lru = new();
            private readonly long _maxCachedBytes;
            private long _cachedBytes;
            private bool _disposed;

            public VideoThumbnailCache(long maxCachedBytes)
            {
                _maxCachedBytes = Math.Max(0L, maxCachedBytes);
            }

            public bool TryGet(
                ThumbnailCacheKey key,
                VideoFrameBufferPool pool,
                out PooledVideoFrame? frame,
                out VideoThumbnailMetadata? metadata)
            {
                frame = null;
                metadata = null;

                lock (_gate)
                {
                    if (_disposed || !_entries.TryGetValue(key, out var entry))
                    {
                        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Video);
                        return false;
                    }

                    if (entry.Node != null)
                    {
                        _lru.Remove(entry.Node);
                        _lru.AddFirst(entry.Node);
                    }

                    var rented = pool.Rent(entry.Width, entry.Height, entry.Stride, entry.TimestampSeconds);
                    entry.Buffer.AsSpan(0, entry.ByteLength).CopyTo(rented.WritableSpan);
                    frame = rented;
                    metadata = entry.Metadata;
                    CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Video);
                    return true;
                }
            }

            public void Store(ThumbnailCacheKey key, PooledVideoFrame frame, VideoThumbnailMetadata metadata)
            {
                if (_maxCachedBytes <= 0 || frame.ByteLength <= 0 || frame.ByteLength > _maxCachedBytes)
                {
                    return;
                }

                byte[] copy = ArrayPool<byte>.Shared.Rent(frame.ByteLength);
                frame.Span.CopyTo(copy.AsSpan(0, frame.ByteLength));
                bool stored = false;

                try
                {
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        if (_entries.Remove(key, out var existing))
                        {
                            if (existing.Node != null)
                            {
                                _lru.Remove(existing.Node);
                            }
                            _cachedBytes = Math.Max(0L, _cachedBytes - existing.ByteLength);
                            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Video, deltaBytes: -existing.ByteLength);
                            ArrayPool<byte>.Shared.Return(existing.Buffer);
                        }

                        while (_cachedBytes + frame.ByteLength > _maxCachedBytes && _lru.Last != null)
                        {
                            var oldestKey = _lru.Last.Value;
                            _lru.RemoveLast();
                            if (_entries.Remove(oldestKey, out var evicted))
                            {
                                _cachedBytes = Math.Max(0L, _cachedBytes - evicted.ByteLength);
                                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Video, deltaBytes: -evicted.ByteLength);
                                CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Video, reclaimedBytes: evicted.ByteLength);
                                ArrayPool<byte>.Shared.Return(evicted.Buffer);
                            }
                        }

                        var node = _lru.AddFirst(key);
                        _entries[key] = new CachedThumbnailEntry
                        {
                            Buffer = copy,
                            Width = frame.Width,
                            Height = frame.Height,
                            Stride = frame.Stride,
                            ByteLength = frame.ByteLength,
                            TimestampSeconds = frame.TimestampSeconds,
                            Metadata = metadata,
                            Node = node
                        };
                        _cachedBytes += frame.ByteLength;
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Video, deltaBytes: frame.ByteLength);
                        stored = true;
                    }
                }
                finally
                {
                    if (!stored)
                    {
                        ArrayPool<byte>.Shared.Return(copy);
                    }
                }
            }

            public void Clear()
            {
                lock (_gate)
                {
                    long prevBytes = _cachedBytes;
                    foreach (var entry in _entries.Values)
                    {
                        ArrayPool<byte>.Shared.Return(entry.Buffer);
                    }
                    _entries.Clear();
                    _lru.Clear();
                    _cachedBytes = 0L;
                    if (prevBytes > 0L)
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Video, deltaBytes: -prevBytes);
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _disposed = true;
                }
                Clear();
            }
        }

        private sealed class PlayerFieldAccessors
        {
            public required Func<FFmpegMediaPlayer, CancellationTokenSource?>? GetCts { get; init; }
            public required Func<FFmpegMediaPlayer, Thread?>? GetPlaybackThread { get; init; }
            public required Func<FFmpegMediaPlayer, object?>? GetLock { get; init; }
            public required Func<FFmpegMediaPlayer, double>? GetPosition { get; init; }
            public required Func<FFmpegMediaPlayer, double>? GetDuration { get; init; }
            public required Func<FFmpegMediaPlayer, double>? GetStartTime { get; init; }
            public required Func<FFmpegMediaPlayer, double>? GetPlaybackStartWallTime { get; init; }
            public required Func<FFmpegMediaPlayer, double>? GetTotalPauseTime { get; init; }
            public required Action<FFmpegMediaPlayer, double>? SetStartTime { get; init; }
            public required Action<FFmpegMediaPlayer, double>? SetPlaybackStartWallTime { get; init; }
            public required Action<FFmpegMediaPlayer, double>? SetTotalPauseTime { get; init; }
            public required Func<FFmpegMediaPlayer, object?>? GetLogger { get; init; }
        }

        private sealed class LoggerFieldAccessors
        {
            public required Func<object, object?>? GetLock { get; init; }
            public required Func<object, string?>? GetFilePath { get; init; }
            public required Func<object, IList?>? GetEntries { get; init; }
            public required Action<object, bool>? SetDisposed { get; init; }
        }

        private static readonly ConcurrentDictionary<Type, PlayerFieldAccessors> PlayerAccessorCache = new();
        private static readonly ConcurrentDictionary<Type, LoggerFieldAccessors> LoggerAccessorCache = new();
        private static readonly ConcurrentDictionary<string, byte> LoggedDiagnosticKeys = new(StringComparer.Ordinal);
        private static readonly PlayerFieldAccessors DefaultPlayerAccessors = BuildPlayerAccessors(typeof(FFmpegMediaPlayer));
        private static readonly LoggerFieldAccessors DefaultLoggerAccessors = BuildLoggerAccessors(typeof(PlayerLogger));
        private static readonly ConcurrentDictionary<string, int> ActiveTempVideoPaths = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private static readonly VideoFrameBufferPool SharedThumbnailBufferPool = new();
        private static readonly VideoThumbnailCache SharedThumbnailCache = new(DefaultThumbnailCacheMaxBytes);

        internal static void MarkTempPathActive(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            string key = NormalizeTrackingPath(path);
            ActiveTempVideoPaths.AddOrUpdate(key, 1, static (_, count) => count + 1);
        }

        internal static void UnmarkTempPathActive(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            string key = NormalizeTrackingPath(path);
            while (ActiveTempVideoPaths.TryGetValue(key, out int current))
            {
                if (current <= 1)
                {
                    if (ActiveTempVideoPaths.TryRemove(new KeyValuePair<string, int>(key, current)))
                    {
                        return;
                    }
                }
                else if (ActiveTempVideoPaths.TryUpdate(key, current - 1, current))
                {
                    return;
                }
            }
        }

        internal static bool IsTempPathActive(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }
            return ActiveTempVideoPaths.ContainsKey(NormalizeTrackingPath(path));
        }

        private static string NormalizeTrackingPath(string path)
        {
            try
            {
                return StoragePathProtection.NormalizeFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private static PlayerFieldAccessors GetPlayerAccessors(Type type)
        {
            return type == typeof(FFmpegMediaPlayer)
                ? DefaultPlayerAccessors
                : PlayerAccessorCache.GetOrAdd(type, BuildPlayerAccessors);
        }

        private static LoggerFieldAccessors GetLoggerAccessors(Type type)
        {
            return type == typeof(PlayerLogger)
                ? DefaultLoggerAccessors
                : LoggerAccessorCache.GetOrAdd(type, BuildLoggerAccessors);
        }

        private static FieldInfo? FindInstanceField(Type type, string fieldName)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (Type? current = type; current != null; current = current.BaseType)
            {
                var field = current.GetField(fieldName, flags);
                if (field != null)
                {
                    return field;
                }
            }

            return null;
        }

        private static PlayerFieldAccessors BuildPlayerAccessors(Type type)
        {
            return new PlayerFieldAccessors
            {
                GetCts = BuildTypedFieldGetter<FFmpegMediaPlayer, CancellationTokenSource?>(type, FindInstanceField(type, "_cancellationTokenSource")),
                GetPlaybackThread = BuildTypedFieldGetter<FFmpegMediaPlayer, Thread?>(type, FindInstanceField(type, "_playbackThread")),
                GetLock = BuildTypedFieldGetter<FFmpegMediaPlayer, object?>(type, FindInstanceField(type, "_lock")),
                GetPosition = BuildTypedFieldGetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_position")),
                GetDuration = BuildTypedFieldGetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_duration")),
                GetStartTime = BuildTypedFieldGetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_startTime")),
                GetPlaybackStartWallTime = BuildTypedFieldGetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_playbackStartWallTime")),
                GetTotalPauseTime = BuildTypedFieldGetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_totalPauseTime")),
                SetStartTime = BuildTypedFieldSetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_startTime")),
                SetPlaybackStartWallTime = BuildTypedFieldSetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_playbackStartWallTime")),
                SetTotalPauseTime = BuildTypedFieldSetter<FFmpegMediaPlayer, double>(type, FindInstanceField(type, "_totalPauseTime")),
                GetLogger = BuildTypedFieldGetter<FFmpegMediaPlayer, object?>(type, FindInstanceField(type, "_logger"))
            };
        }

        private static LoggerFieldAccessors BuildLoggerAccessors(Type type)
        {
            return new LoggerFieldAccessors
            {
                GetLock = BuildTypedFieldGetter<object, object?>(type, FindInstanceField(type, "_lock")),
                GetFilePath = BuildTypedFieldGetter<object, string?>(type, FindInstanceField(type, "_logFilePath")),
                GetEntries = BuildTypedFieldGetter<object, IList?>(type, FindInstanceField(type, "_logEntries")),
                SetDisposed = BuildTypedFieldSetter<object, bool>(type, FindInstanceField(type, "_disposed"))
            };
        }

        private static Func<TInstance, TField>? BuildTypedFieldGetter<TInstance, TField>(Type targetType, FieldInfo? field)
        {
            if (field == null || field.IsStatic)
            {
                return null;
            }

            bool isCompatible = typeof(TField).IsValueType
                ? field.FieldType == typeof(TField)
                : typeof(TField).IsAssignableFrom(field.FieldType);
            if (!isCompatible)
            {
                LogDiagnosticOnce(
                    $"getter_mismatch:{targetType.FullName}.{field.Name}",
                    $"Field type mismatch for {targetType.Name}.{field.Name} ({field.FieldType.Name} vs {typeof(TField).Name}); getter disabled.");
                return null;
            }

            try
            {
                var param = Expression.Parameter(typeof(TInstance), "instance");
                Type declaringType = field.DeclaringType ?? targetType;
                Expression typedInstance = declaringType == typeof(TInstance) ? param : Expression.Convert(param, declaringType);
                Expression fieldExpr = Expression.Field(typedInstance, field);
                Expression resultExpr = fieldExpr.Type == typeof(TField) ? fieldExpr : Expression.Convert(fieldExpr, typeof(TField));
                return Expression.Lambda<Func<TInstance, TField>>(resultExpr, param).Compile();
            }
            catch (Exception ex) when (ex is MemberAccessException or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
            {
                LogDiagnosticOnce($"getter:{targetType.FullName}.{field.Name}", $"Compiled getter unavailable for {targetType.Name}.{field.Name}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return null;
            }
        }

        private static Action<TInstance, TField>? BuildTypedFieldSetter<TInstance, TField>(Type targetType, FieldInfo? field)
        {
            if (field == null || field.IsStatic || field.IsInitOnly || field.FieldType != typeof(TField))
            {
                return null;
            }

            try
            {
                var instanceParam = Expression.Parameter(typeof(TInstance), "instance");
                var valueParam = Expression.Parameter(typeof(TField), "value");
                Type declaringType = field.DeclaringType ?? targetType;
                Expression typedInstance = declaringType == typeof(TInstance) ? instanceParam : Expression.Convert(instanceParam, declaringType);
                Expression fieldExpr = Expression.Field(typedInstance, field);
                Expression assignExpr = Expression.Assign(fieldExpr, valueParam);
                return Expression.Lambda<Action<TInstance, TField>>(assignExpr, instanceParam, valueParam).Compile();
            }
            catch (Exception ex) when (ex is MemberAccessException or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
            {
                LogDiagnosticOnce($"setter:{targetType.FullName}.{field.Name}", $"Compiled setter unavailable for {targetType.Name}.{field.Name}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return null;
            }
        }

        private static void LogDiagnosticOnce(string key, string message)
        {
            if (LoggedDiagnosticKeys.TryAdd(key, 0))
            {
                Logger.Debug(message);
            }
        }

        private static bool EnsureFFmpegInitialized(out string? error)
        {
            try
            {
                FFmpegRuntime.Initialize();
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = ex.Message;
                return false;
            }
        }

        public static FFmpegHardwareAccelCapabilities GetHardwareAccelCapabilities()
            => FFmpegRuntime.GetHardwareAccelCapabilities();

        public static void ClearThumbnailCache()
        {
            SharedThumbnailCache.Clear();
            SharedThumbnailBufferPool.Clear();
        }

        internal static bool TryExtractFastThumbnail(
            string filePath,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out string? error,
            CancellationToken cancellationToken = default)
        {
            return TryExtractFastThumbnail(
                filePath,
                targetPosition,
                maxWidth,
                maxHeight,
                SharedThumbnailBufferPool,
                out frame,
                out metadata,
                out error,
                cancellationToken);
        }

        internal static bool TryExtractFastThumbnail(
            string filePath,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            VideoFrameBufferPool pool,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out string? error,
            CancellationToken cancellationToken = default)
        {
            frame = null;
            metadata = null;
            error = null;
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "Video file path cannot be empty.";
                return false;
            }

            if (pool == null)
            {
                error = "Video frame buffer pool cannot be null.";
                return false;
            }

            string normalizedPath;
            long fileLength;
            long lastWriteTicks;
            try
            {
                normalizedPath = Path.GetFullPath(filePath);
                var info = new FileInfo(normalizedPath);
                if (!info.Exists)
                {
                    error = $"Video file not found: {filePath}";
                    return false;
                }

                fileLength = info.Length;
                lastWriteTicks = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error = ex.Message;
                return false;
            }

            int normalizedMaxWidth = Math.Max(0, maxWidth);
            int normalizedMaxHeight = Math.Max(0, maxHeight);
            long positionMs = (long)Math.Round(Math.Max(0.0, targetPosition.TotalMilliseconds));
            var cacheKey = new ThumbnailCacheKey(
                normalizedPath,
                fileLength,
                lastWriteTicks,
                positionMs,
                normalizedMaxWidth,
                normalizedMaxHeight);

            if (SharedThumbnailCache.TryGet(cacheKey, pool, out frame, out metadata))
            {
                return true;
            }

            if (!EnsureFFmpegInitialized(out error))
            {
                return false;
            }

            if (!FFmpegVideoStreamDecoder.TryExtractThumbnail(
                normalizedPath,
                targetPosition,
                normalizedMaxWidth,
                normalizedMaxHeight,
                pool,
                out frame,
                out metadata,
                out error,
                allowHardwareDecode: true,
                cancellationToken))
            {
                return false;
            }

            if (frame != null && metadata != null)
            {
                SharedThumbnailCache.Store(cacheKey, frame, metadata);
            }

            return true;
        }

        internal static bool TryExtractFastThumbnail(
            Stream seekableStream,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out string? error,
            CancellationToken cancellationToken = default)
        {
            return TryExtractFastThumbnail(
                seekableStream,
                targetPosition,
                maxWidth,
                maxHeight,
                SharedThumbnailBufferPool,
                out frame,
                out metadata,
                out error,
                cancellationToken);
        }

        internal static bool TryExtractFastThumbnail(
            Stream seekableStream,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            VideoFrameBufferPool pool,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out string? error,
            CancellationToken cancellationToken = default)
        {
            frame = null;
            metadata = null;
            error = null;
            cancellationToken.ThrowIfCancellationRequested();

            if (!EnsureFFmpegInitialized(out error))
            {
                return false;
            }

            return FFmpegVideoStreamDecoder.TryExtractThumbnail(
                seekableStream,
                targetPosition,
                Math.Max(0, maxWidth),
                Math.Max(0, maxHeight),
                pool,
                out frame,
                out metadata,
                out error,
                allowHardwareDecode: true,
                cancellationToken);
        }

        private static readonly HashSet<string> NativeFFmpegExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".webm",
            ".mp4",
            ".m4v",
            ".mov",
            ".ogv",
            ".ogg",
            ".avi",
            ".mkv",
            ".mpg",
            ".mpeg",
            ".flv",
            ".wmv",
            ".asf",
            ".ts",
            ".m2ts"
        };

        public static string GetDefaultTempDirectory()
        {
            string videoDir;
            try
            {
                videoDir = TempStorageRouter.Default.ResolveTempDirectory(subFolder: "Video", requireFreeSpace: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                videoDir = !string.IsNullOrWhiteSpace(localAppData)
                    ? Path.Combine(localAppData, "AssetStudio", "Temp", "Video")
                    : Path.Combine(Path.GetTempPath(), "AssetStudio", "Temp", "Video");
            }

            TryEnsureOwnedTempMarkerSafe(videoDir);
            return videoDir;
        }

        private static void TryEnsureOwnedTempMarkerSafe(string directory)
        {
            try
            {
                string normalized = StoragePathProtection.NormalizeFullPath(directory);
                if (!StoragePathProtection.IsFileSystemRoot(normalized)
                    && !StoragePathProtection.IsProtectedPath(normalized, TempStorageRouter.Default.GetProtectedRoots())
                    && !StoragePathProtection.HasReparsePointInChain(normalized, normalized))
                {
                    StoragePathProtection.WriteOwnershipMarker(normalized, "temp");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Logger.Debug($"Skipped video temp ownership marker at '{directory}': {ex.Message}");
            }
        }

        public static string SanitizeExtension(string? extension, string fallback = ".mp4")
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return fallback;
            }

            var trimmed = extension.Trim();
            if (!trimmed.StartsWith(".", StringComparison.Ordinal))
            {
                trimmed = "." + trimmed;
            }

            foreach (var ch in Path.GetInvalidFileNameChars())
            {
                if (trimmed.IndexOf(ch) >= 0)
                {
                    return fallback;
                }
            }

            return trimmed.Length > 1 ? trimmed.ToLowerInvariant() : fallback;
        }

        /// <summary>
        /// Determines whether a container/codec requires an external proxy transcode or can be played directly by FFmpeg.
        /// Standard game video containers (WEBM VP8/VP9, MP4 H.264/HEVC, MOV, OGV Theora, AVI, MKV, etc.) are natively
        /// decoded by bundled FFmpeg libavformat/libavcodec and must NEVER be re-transcoded for preview.
        /// </summary>
        public static bool ShouldUseProxyTranscode(string? extension, ReadOnlySpan<byte> headerBytes = default)
        {
            var info = InspectBytesAndExtension(headerBytes, extension);
            return info.RequiresProxyTranscode;
        }

        public static VideoCodecContainerInfo InspectVideoClip(VideoClip? videoClip, ReadOnlySpan<byte> headerBytes = default)
        {
            if (videoClip == null)
            {
                return new VideoCodecContainerInfo
                {
                    ContainerFormat = "Unknown",
                    VideoCodec = "Unknown",
                    RecommendedExtension = ".mp4",
                    IsNativelySupportedByFFmpeg = false,
                    RequiresProxyTranscode = false
                };
            }

            var rawExt = Path.GetExtension(videoClip.m_OriginalPath);
            var baseInfo = InspectBytesAndExtension(headerBytes, rawExt, videoClip.m_ExternalResources?.m_Size ?? 0L);
            double fps = videoClip.m_FrameRate > 0 && !double.IsNaN(videoClip.m_FrameRate) && !double.IsInfinity(videoClip.m_FrameRate)
                ? videoClip.m_FrameRate
                : baseInfo.FrameRate;
            ulong frames = videoClip.m_FrameCount;
            double durationSeconds = fps > 0 && frames > 0 ? frames / fps : 0.0;

            return new VideoCodecContainerInfo
            {
                ContainerFormat = baseInfo.ContainerFormat,
                VideoCodec = baseInfo.VideoCodec,
                RecommendedExtension = baseInfo.RecommendedExtension,
                Width = (int)videoClip.m_Width,
                Height = (int)videoClip.m_Height,
                ProxyWidth = (int)videoClip.m_ProxyWidth,
                ProxyHeight = (int)videoClip.m_ProxyHeight,
                FrameRate = fps,
                FrameCount = frames,
                EstimatedDurationSeconds = durationSeconds,
                ByteSize = videoClip.m_ExternalResources?.m_Size ?? 0L,
                HasAudio = videoClip.HasAudio,
                IsNativelySupportedByFFmpeg = baseInfo.IsNativelySupportedByFFmpeg,
                RequiresProxyTranscode = baseInfo.RequiresProxyTranscode
            };
        }

        public static VideoCodecContainerInfo InspectBytesAndExtension(
            ReadOnlySpan<byte> headerBytes,
            string? fallbackExtension,
            long byteSize = 0)
        {
            var ext = SanitizeExtension(fallbackExtension, ".mp4");

            if (!headerBytes.IsEmpty && headerBytes.Length >= 4)
            {
                var sniffed = MovieTexturePreviewService.InspectBytes(headerBytes, "VideoProbe");
                if (sniffed.HasMovieData && !string.Equals(sniffed.DetectedFormat, "Unknown", StringComparison.OrdinalIgnoreCase))
                {
                    var sniffedExt = SanitizeExtension(sniffed.RecommendedExtension, ext);
                    bool nativeSupported = NativeFFmpegExtensions.Contains(sniffedExt);
                    return new VideoCodecContainerInfo
                    {
                        ContainerFormat = sniffed.DetectedFormat,
                        VideoCodec = !string.IsNullOrWhiteSpace(sniffed.VideoCodec) ? sniffed.VideoCodec : InferCodecFromExtension(sniffedExt),
                        RecommendedExtension = sniffedExt,
                        Width = sniffed.Width,
                        Height = sniffed.Height,
                        FrameRate = sniffed.FrameRate,
                        ByteSize = byteSize > 0 ? byteSize : headerBytes.Length,
                        HasAudio = sniffed.HasEmbeddedAudio,
                        IsNativelySupportedByFFmpeg = nativeSupported,
                        RequiresProxyTranscode = false
                    };
                }
            }

            var container = InferContainerFromExtension(ext);
            var codec = InferCodecFromExtension(ext);
            bool isNative = NativeFFmpegExtensions.Contains(ext);

            return new VideoCodecContainerInfo
            {
                ContainerFormat = container,
                VideoCodec = codec,
                RecommendedExtension = ext,
                ByteSize = Math.Max(0L, byteSize),
                IsNativelySupportedByFFmpeg = isNative,
                RequiresProxyTranscode = false
            };
        }

        private static string InferContainerFromExtension(string ext)
        {
            return ext.ToLowerInvariant() switch
            {
                ".webm" => "WebM",
                ".mp4" or ".m4v" => "MP4",
                ".mov" => "QuickTime MOV",
                ".ogv" or ".ogg" => "Ogg Theora",
                ".avi" => "AVI",
                ".mkv" => "Matroska (MKV)",
                ".mpg" or ".mpeg" => "MPEG",
                ".flv" => "FLV",
                ".wmv" or ".asf" => "WMV/ASF",
                _ => ext.TrimStart('.').ToUpperInvariant()
            };
        }

        private static string InferCodecFromExtension(string ext)
        {
            return ext.ToLowerInvariant() switch
            {
                ".webm" => "VP8/VP9",
                ".mp4" or ".m4v" or ".mov" => "H.264/HEVC",
                ".ogv" or ".ogg" => "Theora",
                ".avi" => "AVI Video",
                ".mkv" => "Matroska Video",
                ".mpg" or ".mpeg" => "MPEG-1/2",
                ".flv" => "FLV Video",
                ".wmv" or ".asf" => "WMV",
                _ => "Native"
            };
        }

        /// <summary>
        /// Neutralizes <see cref="FFmpegMediaPlayer"/>'s internal <see cref="PlayerLogger"/> so it never allocates JSON
        /// strings on every audio packet or blocks <c>lock (_lock)</c> flushing multi-megabyte <c>debug/player-log-*.json</c> files.
        /// </summary>
        public static void DisablePlayerDiskLogger(FFmpegMediaPlayer? player)
        {
            if (player == null)
            {
                return;
            }

            try
            {
                var playerAccessors = GetPlayerAccessors(player.GetType());
                var loggerObj = playerAccessors.GetLogger?.Invoke(player);
                if (loggerObj == null)
                {
                    return;
                }

                var loggerAccessors = GetLoggerAccessors(loggerObj.GetType());
                var lockObj = loggerAccessors.GetLock?.Invoke(loggerObj);
                var logFilePath = loggerAccessors.GetFilePath?.Invoke(loggerObj);

                if (lockObj != null)
                {
                    lock (lockObj)
                    {
                        loggerAccessors.SetDisposed?.Invoke(loggerObj, true);
                        loggerAccessors.GetEntries?.Invoke(loggerObj)?.Clear();
                    }
                }
                else
                {
                    loggerAccessors.SetDisposed?.Invoke(loggerObj, true);
                    loggerAccessors.GetEntries?.Invoke(loggerObj)?.Clear();
                }

                if (!string.IsNullOrEmpty(logFilePath) && File.Exists(logFilePath))
                {
                    MediaTempFiles.TryDeleteNow(logFilePath);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDiagnosticOnce("disable_logger", $"Failed to disable FFmpegMediaPlayer disk logger: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        /// <summary>
        /// Cancels <see cref="FFmpegMediaPlayer"/>'s internal playback loop token and joins <c>_playbackThread</c>
        /// OUTSIDE <c>player._lock</c> so <c>PlaybackLoop</c> can acquire <c>player._lock</c> and exit in &lt;5ms
        /// instead of hitting the 1000ms self-deadlock inside <c>FFmpegMediaPlayer.Stop()</c>.
        /// </summary>
        public static bool SignalAndJoinPlaybackThread(
            FFmpegMediaPlayer? player,
            int joinTimeoutMs = VideoPlayerTeardownQueue.DefaultPlaybackThreadJoinTimeoutMs)
        {
            if (player == null)
            {
                return true;
            }

            try
            {
                var accessors = GetPlayerAccessors(player.GetType());
                var cts = accessors.GetCts?.Invoke(player);
                if (cts != null)
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (AggregateException ex)
                    {
                        LogDiagnosticOnce("cancel_playback_cts", $"Playback cancellation callback faulted: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    }
                }

                try
                {
                    player.AudioPlayer?.Stop();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogDiagnosticOnce("stop_audio_backend", $"Audio backend stop faulted during video teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }

                var playbackThread = accessors.GetPlaybackThread?.Invoke(player);
                if (playbackThread != null
                    && playbackThread.IsAlive
                    && !ReferenceEquals(Thread.CurrentThread, playbackThread))
                {
                    return playbackThread.Join(Math.Max(10, joinTimeoutMs));
                }

                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDiagnosticOnce("signal_join_thread", $"Failed to signal/join video playback thread: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return false;
            }
        }

        /// <summary>
        /// Reads <see cref="FFmpegMediaPlayer"/>'s exact double-precision <c>_position</c> in milliseconds.
        /// Unlike <c>player.Position * player.Length</c>, this avoids float truncation and still reports accurate
        /// timestamps when a container omits duration metadata (<c>player.Length == 0</c>).
        /// </summary>
        public static double TryGetPlayerPositionMs(FFmpegMediaPlayer? player)
        {
            if (player == null)
            {
                return 0.0;
            }

            var accessors = GetPlayerAccessors(player.GetType());
            if (accessors.GetPosition != null)
            {
                try
                {
                    double posSec = accessors.GetPosition(player);
                    if (!double.IsNaN(posSec) && !double.IsInfinity(posSec) && posSec >= 0.0)
                    {
                        return posSec * 1000.0;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogDiagnosticOnce("get_position", $"Failed to read video player position: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            return player.Length > 0 ? Math.Max(0.0, player.Position * (double)player.Length) : 0.0;
        }

        /// <summary>
        /// Seeks <see cref="FFmpegMediaPlayer"/> and guards against its small-seek audio resync bug:
        /// <c>Seek()</c> zeroes <c>_startTime</c> and <c>_playbackStartWallTime</c> expecting <c>ProcessVideoPacket</c>
        /// to observe <c>_needsResync == true</c>, but <c>ProcessAudioPacket</c> can clear <c>_needsResync</c> first;
        /// when the seek delta is &lt;= 1s, <c>ProcessVideoPacket</c> then skips its discontinuity reset and paces
        /// against a zeroed baseline (causing runaway fast-forward). Shifting <c>_startTime</c> by the seek delta while
        /// keeping <c>_needsResync = true</c> guarantees exact wall-clock pacing regardless of packet arrival order.
        /// </summary>
        public static void SafeSeekPlayer(FFmpegMediaPlayer? player, float positionPercent)
        {
            if (player == null)
            {
                return;
            }

            var clamped = Math.Clamp(positionPercent, 0f, 1f);
            var accessors = GetPlayerAccessors(player.GetType());
            var playerLock = accessors.GetLock?.Invoke(player);
            if (playerLock == null)
            {
                player.Seek(clamped);
                return;
            }

            lock (playerLock)
            {
                bool wasPlaying = player.IsPlaying;
                double oldPos = accessors.GetPosition != null ? accessors.GetPosition(player) : 0.0;
                double duration = accessors.GetDuration != null ? accessors.GetDuration(player) : 0.0;
                double oldStart = accessors.GetStartTime != null ? accessors.GetStartTime(player) : 0.0;
                double oldWall = accessors.GetPlaybackStartWallTime != null ? accessors.GetPlaybackStartWallTime(player) : 0.0;
                double oldPause = accessors.GetTotalPauseTime != null ? accessors.GetTotalPauseTime(player) : 0.0;

                player.Seek(clamped);

                if (wasPlaying && duration > 0.0 && oldWall > 0.0)
                {
                    double targetSec = duration * clamped;
                    double delta = targetSec - oldPos;
                    if (Math.Abs(delta) <= 1.25)
                    {
                        try
                        {
                            accessors.SetStartTime?.Invoke(player, oldStart + delta);
                            accessors.SetPlaybackStartWallTime?.Invoke(player, oldWall);
                            accessors.SetTotalPauseTime?.Invoke(player, oldPause);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            Logger.Warning($"Failed to restore video playback clock fields after seek: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        }
                    }
                }
            }
        }

        public static void SafeStopPlayer(
            FFmpegMediaPlayer? player,
            int joinTimeoutMs = VideoPlayerTeardownQueue.DefaultPlaybackThreadJoinTimeoutMs)
        {
            if (player == null)
            {
                return;
            }

            SignalAndJoinPlaybackThread(player, joinTimeoutMs);
            try
            {
                player.Stop();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Warning($"Video player stop faulted during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        public static void SafeDisposePlayer(
            FFmpegMediaPlayer? player,
            int joinTimeoutMs = VideoPlayerTeardownQueue.DefaultPlaybackThreadJoinTimeoutMs)
        {
            if (player == null)
            {
                return;
            }

            DisablePlayerDiskLogger(player);
            SignalAndJoinPlaybackThread(player, joinTimeoutMs);
            try
            {
                player.Stop();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Warning($"Video player stop faulted during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
            try
            {
                player.Close();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDiagnosticOnce("player_close", $"Video player close faulted during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
            try
            {
                player.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDiagnosticOnce("player_dispose", $"Video player dispose faulted during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        /// <summary>
        /// Prepares a playable file on disk for a <see cref="VideoClip"/> or raw byte array with per-chunk cancellation.
        /// </summary>
        public static VideoPreviewPreparedFile? PrepareVideoFile(
            string assetIdKey,
            string exportBaseName,
            long pathId,
            string extension,
            VideoClip? videoClip,
            byte[]? rawVideoBytes,
            string tempDirectory,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var ext = SanitizeExtension(extension, ".mp4");
            if (videoClip != null)
            {
                var extRes = videoClip.m_ExternalResources;
                if (extRes == null || extRes.m_Size <= 0 || videoClip.m_VideoData == null)
                {
                    return null;
                }

                long expectedSize = extRes.m_Size;

                // Try zero-copy direct file path if the video occupies an entire uncompressed standalone file on disk at offset 0.
                if (TryResolveDirectStandaloneVideoFile(videoClip, expectedSize, out var directPath))
                {
                    return new VideoPreviewPreparedFile(assetIdKey, directPath, expectedSize, isOwnedTempFile: false);
                }

                // Stream-extract with 1 MiB chunks and responsive cancellation.
                TempStorageRouter.Default.EnsureSpaceOrSpillover(tempDirectory, expectedSize, "Video", out var effectiveTempDir, out _);
                var safeName = SanitizeFileNamePart(exportBaseName);
                var prefix = $"{TempVideoFilePrefix}{safeName}_{pathId.ToString(CultureInfo.InvariantCulture)}_";
                var tempPath = MediaTempFiles.CreateUniquePath(effectiveTempDir, prefix, ext);
                MediaTempFiles.TrackTempPath(tempPath);

                try
                {
                    ExtractVideoClipDataToFile(videoClip, tempPath, expectedSize, cancellationToken);
                }
                catch
                {
                    MediaTempFiles.TryDeleteNow(tempPath);
                    throw;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    MediaTempFiles.TryDeleteNow(tempPath);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var info = new FileInfo(tempPath);
                if (!info.Exists || info.Length <= 0)
                {
                    MediaTempFiles.TryDeleteNow(tempPath);
                    return null;
                }

                return new VideoPreviewPreparedFile(assetIdKey, tempPath, info.Length, isOwnedTempFile: true);
            }

            if (rawVideoBytes == null || rawVideoBytes.Length == 0)
            {
                return null;
            }

            TempStorageRouter.Default.EnsureSpaceOrSpillover(tempDirectory, rawVideoBytes.LongLength, "Video", out var effectiveRawTempDir, out _);
            var rawSafeName = SanitizeFileNamePart(exportBaseName);
            var rawPrefix = $"{TempVideoFilePrefix}{rawSafeName}_{pathId.ToString(CultureInfo.InvariantCulture)}_";
            var rawTempPath = MediaTempFiles.CreateUniquePath(effectiveRawTempDir, rawPrefix, ext);
            MediaTempFiles.TrackTempPath(rawTempPath);
            try
            {
                WriteBytesWithCancellation(rawTempPath, rawVideoBytes, cancellationToken);
            }
            catch
            {
                MediaTempFiles.TryDeleteNow(rawTempPath);
                throw;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                MediaTempFiles.TryDeleteNow(rawTempPath);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var rawInfo = new FileInfo(rawTempPath);
            if (!rawInfo.Exists || rawInfo.Length <= 0)
            {
                MediaTempFiles.TryDeleteNow(rawTempPath);
                return null;
            }

            return new VideoPreviewPreparedFile(assetIdKey, rawTempPath, rawInfo.Length, isOwnedTempFile: true);
        }

        public static void ExtractVideoClipDataToFile(
            VideoClip videoClip,
            string destinationPath,
            long expectedSize,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(videoClip);
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                throw new ArgumentException("Destination path must not be empty.", nameof(destinationPath));
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Primary path: open a thread-safe ReadSession on m_VideoData and copy in 1 MiB chunks with cancellation checks.
            try
            {
                using var session = videoClip.m_VideoData.OpenReadSession();
                CopyReadSessionToFile(session, destinationPath, expectedSize > 0 ? expectedSize : session.Size, cancellationToken);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is FileNotFoundException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                // Fallback: if background connection building (ClearLoadedFilesKeepIndex) disposed resourceFileReaders
                // or loaded the SerializedFile with serializedFilesOnly=true, recover the .resource node directly from
                // DecompressedBundleCache or reload the bundle for preview.
                if (TryExtractFromDecompressedBundleCache(videoClip, destinationPath, expectedSize, cancellationToken))
                {
                    return;
                }

                throw;
            }
        }

        public static void CopyReadSessionToFile(
            ResourceReader.ReadSession session,
            string destinationPath,
            long totalSize,
            CancellationToken cancellationToken,
            int chunkBufferSize = ExtractionChunkBufferSize)
        {
            ArgumentNullException.ThrowIfNull(session);
            cancellationToken.ThrowIfCancellationRequested();

            long bytesToCopy = Math.Min(totalSize, session.Size);
            if (bytesToCopy <= 0)
            {
                throw new InvalidDataException("Video resource stream is empty.");
            }

            int bufferSize = (int)Math.Min(Math.Max(16 * 1024, chunkBufferSize), bytesToCopy);
            var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                using var fs = new FileStream(
                    destinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize,
                    FileOptions.SequentialScan);

                try
                {
                    fs.SetLength(bytesToCopy);
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
                {
                }

                long offset = 0;
                while (offset < bytesToCopy)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(bufferSize, bytesToCopy - offset);
                    int read = session.ReadSegment(offset, buffer, 0, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of video resource at offset {offset} of {bytesToCopy}.");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    fs.Write(buffer, 0, read);
                    offset += read;
                }

                fs.Flush();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public static void ExtractStreamWithCancellation(
            Stream source,
            long sourceOffset,
            long byteCount,
            string destinationPath,
            CancellationToken cancellationToken,
            int chunkBufferSize = ExtractionChunkBufferSize)
        {
            ArgumentNullException.ThrowIfNull(source);
            cancellationToken.ThrowIfCancellationRequested();

            if (byteCount <= 0)
            {
                throw new InvalidDataException("Video stream size must be positive.");
            }

            int bufferSize = (int)Math.Min(Math.Max(16 * 1024, chunkBufferSize), byteCount);
            var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                if (source.CanSeek && source.Position != sourceOffset)
                {
                    source.Position = sourceOffset;
                }

                using var fs = new FileStream(
                    destinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize,
                    FileOptions.SequentialScan);

                try
                {
                    fs.SetLength(byteCount);
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
                {
                }

                long remaining = byteCount;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(bufferSize, remaining);
                    int read = source.Read(buffer, 0, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of video stream with {remaining} bytes remaining.");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    fs.Write(buffer, 0, read);
                    remaining -= read;
                }

                fs.Flush();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public static void WriteBytesWithCancellation(
            string destinationPath,
            byte[] bytes,
            CancellationToken cancellationToken,
            int chunkBufferSize = ExtractionChunkBufferSize)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            cancellationToken.ThrowIfCancellationRequested();

            int chunkSize = Math.Min(Math.Max(16 * 1024, chunkBufferSize), Math.Max(16 * 1024, bytes.Length));
            using var fs = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                chunkSize,
                FileOptions.SequentialScan);

            try
            {
                fs.SetLength(bytes.Length);
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
            {
            }

            int offset = 0;
            while (offset < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(chunkSize, bytes.Length - offset);
                fs.Write(bytes, offset, count);
                offset += count;
            }

            fs.Flush();
        }

        private static bool TryResolveDirectStandaloneVideoFile(
            VideoClip videoClip,
            long expectedSize,
            out string directFilePath)
        {
            directFilePath = string.Empty;
            if (ResourceReader.EnableXorInversionHeuristic || expectedSize <= 0)
            {
                return false;
            }

            var extRes = videoClip.m_ExternalResources;
            if (extRes == null
                || extRes.m_Offset != 0
                || string.IsNullOrWhiteSpace(extRes.m_Source)
                || extRes.m_Source.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var assetsFile = videoClip.assetsFile;
            if (assetsFile == null || assetsFile.reader?.AppliedDecryptionProvider != null)
            {
                return false;
            }

            try
            {
                var normalizedSource = NormalizeArchiveResourcePath(extRes.m_Source);
                var assetsDir = Path.GetDirectoryName(assetsFile.fullName);
                if (!string.IsNullOrEmpty(assetsDir))
                {
                    var candidatePath = Path.Combine(assetsDir, Path.GetFileName(normalizedSource));
                    var info = new FileInfo(candidatePath);
                    if (info.Exists && info.Length == expectedSize)
                    {
                        directFilePath = info.FullName;
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }

            return false;
        }

        private static bool TryExtractFromDecompressedBundleCache(
            VideoClip videoClip,
            string destinationPath,
            long expectedSize,
            CancellationToken cancellationToken)
        {
            var assetsFile = videoClip.assetsFile;
            var assetsManager = assetsFile?.assetsManager;
            var extRes = videoClip.m_ExternalResources;
            if (assetsFile == null || assetsManager == null || extRes == null || string.IsNullOrWhiteSpace(extRes.m_Source))
            {
                return false;
            }

            var bundlePath = !string.IsNullOrWhiteSpace(assetsFile.originalPath) && File.Exists(assetsFile.originalPath)
                ? assetsFile.originalPath
                : (!string.IsNullOrWhiteSpace(assetsFile.fullName) && File.Exists(assetsFile.fullName) ? assetsFile.fullName : null);
            if (string.IsNullOrEmpty(bundlePath))
            {
                return false;
            }

            var normalizedResource = NormalizeArchiveResourcePath(extRes.m_Source);
            var resourceFileName = Path.GetFileName(normalizedResource);

            // Try reading directly from DecompressedBundleCache without reloading the SerializedFile.
            if (assetsManager.DecompressionCache != null
                && assetsManager.DecompressionCache.TryOpenCachedStreamFiles(bundlePath, out var streamFiles, decryptionFingerprint: ReadDecryptionFingerprint(bundlePath)))
            {
                try
                {
                    StreamFile? matched = null;
                    for (int i = 0; i < streamFiles.Length; i++)
                    {
                        var candidate = streamFiles[i];
                        if (string.Equals(candidate.fileName, resourceFileName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(candidate.path, normalizedResource, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = candidate;
                            break;
                        }
                    }

                    if (matched?.stream != null)
                    {
                        long copySize = expectedSize > 0 ? expectedSize : (matched.stream.Length - extRes.m_Offset);
                        if (extRes.m_Offset >= 0 && copySize > 0 && extRes.m_Offset + copySize <= matched.stream.Length)
                        {
                            ExtractStreamWithCancellation(matched.stream, extRes.m_Offset, copySize, destinationPath, cancellationToken);
                            return true;
                        }
                    }
                }
                finally
                {
                    for (int i = 0; i < streamFiles.Length; i++)
                    {
                        try { streamFiles[i]?.stream?.Dispose(); }
                        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                        {
                        }
                    }
                }
            }

            // If the bundle was loaded with serializedFilesOnly=true and skipDecompressionCache=true,
            // reload the bundle for preview so resourceFileReaders is populated, then extract with cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            assetsManager.LoadFilesForPreview(bundlePath);
            cancellationToken.ThrowIfCancellationRequested();

            var refreshedReader = new ResourceReader(extRes.m_Source, assetsFile, extRes.m_Offset, extRes.m_Size);
            videoClip.m_VideoData = refreshedReader;
            using var session = refreshedReader.OpenReadSession();
            CopyReadSessionToFile(session, destinationPath, expectedSize > 0 ? expectedSize : session.Size, cancellationToken);
            return true;
        }

        private static string? ReadDecryptionFingerprint(string bundlePath)
        {
            try
            {
                using var reader = new FileReader(bundlePath);
                return reader.DecryptionFingerprint;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        private static string NormalizeArchiveResourcePath(string path)
        {
            const string archivePrefix = "archive:/";
            if (path.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(archivePrefix.Length);
                int slash = path.IndexOf('/');
                if (slash >= 0)
                {
                    path = path.Substring(slash + 1);
                }
            }

            return path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        }

        private static string SanitizeFileNamePart(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "video";
            }

            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0)
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }

        /// <summary>
        /// Best-effort background cleanup of stale orphaned <c>temp_video_*</c> files left behind in the temp folder
        /// from older sessions.
        /// </summary>
        public static Task CleanupStaleTempVideoFilesInBackground(string? tempDirectory = null, TimeSpan? minAge = null)
        {
            var dir = !string.IsNullOrWhiteSpace(tempDirectory) ? tempDirectory : GetDefaultTempDirectory();
            var threshold = minAge ?? TempStorageRouter.Default.GetCurrentOptions().StaleTempMinAge;

            return Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(dir))
                    {
                        return;
                    }

                    string cleanupRoot = dir;
                    if (!StoragePathProtection.HasValidOwnershipMarker(cleanupRoot))
                    {
                        string? parent = Path.GetDirectoryName(cleanupRoot);
                        if (!string.IsNullOrWhiteSpace(parent)
                            && string.Equals(Path.GetFileName(cleanupRoot), "Video", StringComparison.OrdinalIgnoreCase)
                            && StoragePathProtection.HasValidOwnershipMarker(parent))
                        {
                            TryEnsureOwnedTempMarkerSafe(cleanupRoot);
                        }
                    }

                    var policy = new StorageCleanupPolicy
                    {
                        CleanOrphanTempFiles = true,
                        CleanAbandonedWorkspaces = false,
                        CleanExpiredCheckpoints = false,
                        CleanCorruptSidecars = false,
                        StaleTempMinAge = threshold
                    };

                    StorageCleanupReport report = SafeStorageCleaner.CleanOwnedDirectory(
                        cleanupRoot,
                        policy,
                        additionalProtectedRoots: TempStorageRouter.Default.GetProtectedRoots(),
                        isPathActive: IsTempPathActive,
                        onReclaimedAndInvalid: static (reclaimed, invalid) =>
                        {
                            if (reclaimed > 0L)
                            {
                                CacheCoordinatorRegistry.Default.RecordReclaimedBytes(CacheCategory.Video, bytes: reclaimed);
                            }
                            if (invalid > 0L)
                            {
                                CacheCoordinatorRegistry.Default.RecordInvalidEntry(CacheCategory.Video, count: invalid);
                            }
                        });

                    if (report.DeletedFiles > 0)
                    {
                        Logger.Debug($"Video preview cleanup removed {report.DeletedFiles} stale temp file(s) ({report.ReclaimedBytes} bytes) from '{cleanupRoot}'.");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Logger.Warning($"Failed to clean stale video preview temp files: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            });
        }
    }
}
