#nullable enable
using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;

internal sealed class SceneRenderingCoordinator : IDisposable
{
    internal const double ActivePresentWatchdogTimeoutMs = 2000.0;
    internal const double ActivePresentRecoveryMarginMs = 250.0;
    private const int ActivePresentCheckIntervalMs = 16;

    private readonly Scene3DShaderViewSessionState _state;
    private readonly ISceneRenderingHost _host;
    private readonly Scene3DEnvironmentCoordinator _environment;
    private readonly SceneShaderWaveExecution _waves;
    private readonly SceneDynamicMeshUploader _dynamicMeshes;
    private readonly SceneIncrementalUploads _uploads;
    private readonly SceneFrameBuilder _frames;
    private readonly Func<long> _timestampProvider;
    private readonly long _timestampFrequency;
    private readonly double _activePresentWatchdogTimeoutMs;
    private readonly SceneFrameTimelineRing _timeline;
    private readonly ScenePresentStallMonitor _stallMonitor;
    private readonly Lock _presentLock = new();
    private ShaderPreviewSceneCache? _sessionShaderCache;
    private Func<ExecutionContextToken>? _executionTokenProvider;
    private ExecutionContextToken _environmentLoadToken = ExecutionContextToken.Empty;
    private WalkCollisionEnvelope _walkEnvelope;
    private int _lastWalkTeleportGeneration;
    private IReadOnlySet<int>? _selectedItemIndices;
    private int _evictionKeepSetsInFlight;
    private enum ActivePresentOutcome : byte
    {
        Pending = 0,
        Confirmed = 1,
        TimedOut = 2,
        Failed = 3
    }

    private long _activePresentToken;
    private int _activePresentGeneration;
    private long _activePresentRenderSequence;
    private long _activePresentSequence;
    private long _activePresentCameraRevision;
    private int _activePresentWidth;
    private int _activePresentHeight;
    private long _activePresentStartedTimestamp;
    private Task? _activePresentTask;
    private ActivePresentOutcome _activePresentOutcome;
    private string? _activePresentOutcomeReason;
    private long _lastNonSuccessPresentToken;
    private long _cameraRevision;
    private long _lastInputTimestamp;
    private long _lastPresentedCameraRevision;
    private long _recoveredStalledPresentCount;
    private long _transientPresentTimeoutCount;
    private ScenePresentationChange? _presentationChange;
    private Scene3DPreviewSnapshot? _retainedImageSnapshot;

    internal int MinimumFrameIntervalMs
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    private int PendingFrameDelay()
    {
        if (MinimumFrameIntervalMs == 0) return 0;
        double remaining = MinimumFrameIntervalMs - ElapsedMillisecondsSince(_state.LastStreamingRenderTimestamp);
        return remaining > 0 ? (int)Math.Ceiling(remaining) : 0;
    }

    internal void NotifyCameraCut() => _state.Worker?.NotifyCameraCut();

    public void UpdateWalkCollisionEnvelope(WalkCollisionEnvelope envelope)
    {
        if (envelope.TeleportGeneration != _lastWalkTeleportGeneration)
        {
            _lastWalkTeleportGeneration = envelope.TeleportGeneration;
            _state.Worker?.NotifyCameraCut();
        }
        _walkEnvelope = envelope;
    }

    public void UpdateSelectedItems(IReadOnlySet<int>? selectedItemIndices) => _selectedItemIndices = selectedItemIndices;

    internal void TriggerDistantResourceEviction(Scene3DShaderViewRequest request, long targetBytesToFree)
    {
        var worker = _state.Worker;
        var snapshot = request.Snapshot;
        if (worker == null || !ReferenceEquals(_state.Snapshot, snapshot) || !_state.HasRenderedUnifiedFrame)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _evictionKeepSetsInFlight, 1, 0) != 0)
        {
            return;
        }

        bool started = false;
        Scene3DRenderItem[]? draws = null;
        try
        {
            int generation = _state.Generation;
            var selected = _selectedItemIndices;
            var walk = _walkEnvelope;
            int count = request.Items.Count;
            draws = ArrayPool<Scene3DRenderItem>.Shared.Rent(count);
            for (int i = 0; i < count; i++) draws[i] = request.Items[i].Item;
            int[]? sessionKeys = _state.UploadedSessionMeshKeys.Count > 0 ? _state.UploadedSessionMeshKeys.ToArray() : null;
            int[]? animKeys = _state.UploadedAnimatedMeshKeys.Count > 0 ? _state.UploadedAnimatedMeshKeys.ToArray() : null;

            _ = Task.Run(() =>
            {
                try
                {
                    if (_host.IsClosingOrClosed
                        || generation != _state.Generation
                        || !ReferenceEquals(_state.Snapshot, snapshot)
                        || !ReferenceEquals(_state.Worker, worker))
                    {
                        return;
                    }

                    var keepSets = SceneStreamingKeepSets.Compute(snapshot, draws.AsSpan(0, count), selected, walk);
                    if (sessionKeys != null)
                    {
                        for (int i = 0; i < sessionKeys.Length; i++)
                        {
                            keepSets.KeepMeshKeys.Add(Scene3DShaderKeyCodec.SessionShaderMeshKey(sessionKeys[i]));
                        }
                    }
                    if (animKeys != null)
                    {
                        for (int i = 0; i < animKeys.Length; i++)
                        {
                            keepSets.KeepMeshKeys.Add(Scene3DShaderKeyCodec.AnimatedShaderMeshKey(animKeys[i]));
                        }
                    }

                    if (_host.IsClosingOrClosed
                        || generation != _state.Generation
                        || !ReferenceEquals(_state.Snapshot, snapshot)
                        || !ReferenceEquals(_state.Worker, worker))
                    {
                        return;
                    }

                    worker.ScheduleDistantResourceEviction(
                        keepSets.KeepMeshKeys,
                        keepSets.KeepTextureKeys,
                        targetBytesToFree,
                        onMeshesEvicted: evictedKeys => HandleEvictedGpuMeshes(snapshot, generation, evictedKeys),
                        onMaterialsEvicted: evictedMatKeys => HandleEvictedGpuMaterials(snapshot, generation, evictedMatKeys));
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogWarningOnce("distant-eviction-keepsets", ex.Message, $"Distant resource keep-set evaluation failed: {ex.Message}");
                }
                finally
                {
                    ArrayPool<Scene3DRenderItem>.Shared.Return(draws, clearArray: true);
                    Interlocked.Exchange(ref _evictionKeepSetsInFlight, 0);
                }
            });
            started = true;
        }
        finally
        {
            if (!started)
            {
                if (draws != null) ArrayPool<Scene3DRenderItem>.Shared.Return(draws, clearArray: true);
                Interlocked.Exchange(ref _evictionKeepSetsInFlight, 0);
            }
        }
    }

    private void HandleEvictedGpuMeshes(Scene3DPreviewSnapshot snapshot, int generation, int[] evictedMeshKeys)
    {
        if (evictedMeshKeys == null || evictedMeshKeys.Length == 0 || _host.IsClosingOrClosed)
        {
            return;
        }

        _host.PostToUi(() =>
        {
            if (_host.IsClosingOrClosed
                || generation != _state.Generation
                || !ReferenceEquals(_state.Snapshot, snapshot))
            {
                return;
            }

            bool changed = false;
            for (int i = 0; i < evictedMeshKeys.Length; i++)
            {
                int meshKey = evictedMeshKeys[i];
                if (meshKey >= 0)
                {
                    if (_state.MeshTiers.Remove(meshKey))
                    {
                        changed = true;
                    }
                    _state.FastUploadedMeshIndices.TryRemove(meshKey, out _);
                    _state.DispatchedFastMeshIndices.Remove(meshKey);
                }
                else if (Scene3DShaderKeyCodec.TryDecodeSessionShaderMeshKey(meshKey, out int sessionMeshIdx))
                {
                    changed |= _state.UploadedSessionMeshKeys.Remove(sessionMeshIdx);
                }
                else if (Scene3DShaderKeyCodec.TryDecodeAnimatedShaderMeshKey(meshKey, out int animItemIdx))
                {
                    changed |= _state.UploadedAnimatedMeshKeys.Remove(animItemIdx);
                }
            }

            if (changed)
            {
                _state.DrawStateDirty = true;
                _state.HasMoreToPrepare = true;
                _state.NeedsFrameRefresh = true;
                _state.EvictionRevision++;
                _host.EnsureFrameLoopRunning();
            }
        }, Scene3DUiDispatchPriority.Normal);
    }

    private void HandleEvictedGpuMaterials(Scene3DPreviewSnapshot snapshot, int generation, int[] evictedMaterialKeys)
    {
        if (evictedMaterialKeys == null || evictedMaterialKeys.Length == 0 || _host.IsClosingOrClosed)
        {
            return;
        }

        _host.PostToUi(() =>
        {
            if (_host.IsClosingOrClosed
                || generation != _state.Generation
                || !ReferenceEquals(_state.Snapshot, snapshot))
            {
                return;
            }

            bool changed = false;
            for (int i = 0; i < evictedMaterialKeys.Length; i++)
            {
                int matKey = evictedMaterialKeys[i];
                if (matKey == 0)
                {
                    continue;
                }

                if (_state.MaterialStates.Remove(matKey))
                {
                    changed = true;
                }
                _state.AnimatedMaterials.Remove(matKey);
                _state.MaterialsRequiringFullMesh.Remove(matKey);
            }

            if (changed)
            {
                _state.DrawStateDirty = true;
                _ = GetOrBuildDrawStateSnapshot();
                _state.HasMoreToPrepare = true;
                _state.NeedsFrameRefresh = true;
                _state.EvictionRevision++;
                _host.EnsureFrameLoopRunning();
            }
        }, Scene3DUiDispatchPriority.Normal);
    }

    internal SceneFrameTimelineRing FrameTimeline => _timeline;
    internal ScenePresentStallMonitor StallMonitor => _stallMonitor;
    internal long CurrentCameraRevision => Volatile.Read(ref _cameraRevision);
    internal long LastPresentedCameraRevision => Volatile.Read(ref _lastPresentedCameraRevision);
    internal long RecoveredStalledPresentCount => Interlocked.Read(ref _recoveredStalledPresentCount);
    internal long TransientPresentTimeoutCount => Interlocked.Read(ref _transientPresentTimeoutCount);

    internal bool HasActivePresent
    {
        get
        {
            lock (_presentLock)
            {
                return _activePresentToken != 0L || Volatile.Read(ref _state.ActivePresentToken) != 0L;
            }
        }
    }

    internal SceneStallProbeState CaptureStallProbeState()
    {
        long token;
        int presentGen;
        long presentSeq;
        double ageMs;
        lock (_presentLock)
        {
            token = _activePresentToken != 0L ? _activePresentToken : Volatile.Read(ref _state.ActivePresentToken);
            presentGen = _activePresentGeneration;
            presentSeq = _activePresentSequence;
            ageMs = token != 0L && _activePresentStartedTimestamp > 0L
                ? ElapsedMillisecondsSince(_activePresentStartedTimestamp)
                : 0.0;
        }

        var worker = _state.Worker;
        return new SceneStallProbeState(
            Generation: _state.Generation,
            ActivePresentToken: token,
            ActivePresentGeneration: presentGen,
            ActivePresentSequence: presentSeq,
            ActivePresentAgeMilliseconds: ageMs,
            WorkerRenderBusy: worker is { IsRenderBusy: true },
            HasDeferredRenderBehindPresent: _state.HasDeferredRenderBehindPresent,
            ConsecutiveSharedBusyCount: _state.ConsecutiveSharedBusyCount,
            ConsecutivePresentBusyCount: _state.ConsecutivePresentBusyCount,
            BridgeSlots: worker?.CaptureD3D12BridgeSlotTelemetry() ?? Array.Empty<D3D12BridgeSlotTelemetry>(),
            WaitSummary: worker?.CaptureD3D12WaitDiagnostics());
    }

    private long BeginActivePresent(
        int generation,
        long renderSequence,
        long presentSequence,
        long cameraRevision,
        int width,
        int height)
    {
        long now = _timestampProvider();
        long presentToken = Interlocked.Increment(ref _state.NextPresentToken);
        lock (_presentLock)
        {
            _activePresentToken = presentToken;
            _activePresentGeneration = generation;
            _activePresentRenderSequence = renderSequence;
            _activePresentSequence = presentSequence;
            _activePresentCameraRevision = cameraRevision;
            _activePresentWidth = width;
            _activePresentHeight = height;
            _activePresentStartedTimestamp = now;
            _activePresentTask = null;
            _activePresentOutcome = ActivePresentOutcome.Pending;
            _activePresentOutcomeReason = null;
            Volatile.Write(ref _state.ActivePresentToken, presentToken);
        }

        _stallMonitor.NotifyPresentStarted(generation, cameraRevision, now);
        return presentToken;
    }

    private void AttachActivePresentTask(long presentToken, Task presentTask)
    {
        lock (_presentLock)
        {
            if (_activePresentToken == presentToken)
            {
                _activePresentTask = presentTask;
            }
        }
    }

    private void ClearActivePresentForTransition(
        int nextGeneration,
        SceneFrameOutcomeKind outcome,
        string reason)
    {
        int oldGeneration = 0;
        long oldRenderSequence = 0L;
        lock (_presentLock)
        {
            if (_activePresentToken != 0L)
            {
                oldGeneration = _activePresentGeneration;
                oldRenderSequence = _activePresentRenderSequence;
            }
            _activePresentToken = 0L;
            _activePresentGeneration = 0;
            _activePresentRenderSequence = 0L;
            _activePresentSequence = 0L;
            _activePresentCameraRevision = 0L;
            _activePresentWidth = 0;
            _activePresentHeight = 0;
            _activePresentStartedTimestamp = 0L;
            _activePresentTask = null;
            _activePresentOutcome = ActivePresentOutcome.Pending;
            _activePresentOutcomeReason = null;
            Volatile.Write(ref _state.ActivePresentToken, 0L);
        }

        if (oldRenderSequence > 0L)
        {
            _timeline.MarkOutcome(oldGeneration, oldRenderSequence, outcome, reason, _timestampProvider());
        }
        _stallMonitor.Reset(nextGeneration);
    }

    internal bool TryRecoverStalledActivePresent()
    {
        long activeToken;
        int presentGeneration;
        long renderSequence;
        long cameraRevision = 0L;
        ActivePresentOutcome outcome = ActivePresentOutcome.Pending;
        string? outcomeReason = null;
        bool taskAlreadyCompleted = false;
        bool taskFaulted = false;
        bool taskCanceled = false;
        long now = _timestampProvider();

        lock (_presentLock)
        {
            activeToken = _activePresentToken;
            long stateToken = Volatile.Read(ref _state.ActivePresentToken);
            if (activeToken == 0L)
            {
                if (stateToken == 0L)
                {
                    return false;
                }
                activeToken = stateToken;
                presentGeneration = _state.Generation;
                renderSequence = _state.LastAppliedRenderSequence;
                if (_activePresentStartedTimestamp <= 0L)
                {
                    _activePresentStartedTimestamp = now;
                    return false;
                }
                if (ElapsedMillisecondsSince(_activePresentStartedTimestamp, now) < _activePresentWatchdogTimeoutMs)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _state.ActivePresentToken, 0L, activeToken) != activeToken)
                {
                    return false;
                }
                _activePresentStartedTimestamp = 0L;
            }
            else
            {
                presentGeneration = _activePresentGeneration;
                renderSequence = _activePresentRenderSequence;
                cameraRevision = _activePresentCameraRevision;
                outcome = _activePresentOutcome;
                outcomeReason = _activePresentOutcomeReason;
                if (_activePresentTask is { IsCompleted: true } completedTask)
                {
                    taskAlreadyCompleted = true;
                    taskFaulted = completedTask.IsFaulted;
                    taskCanceled = completedTask.IsCanceled;
                }
                else
                {
                    if (_activePresentStartedTimestamp <= 0L)
                    {
                        _activePresentStartedTimestamp = now;
                        return false;
                    }
                    if (ElapsedMillisecondsSince(_activePresentStartedTimestamp, now) < _activePresentWatchdogTimeoutMs)
                    {
                        return false;
                    }
                }

                _activePresentToken = 0L;
                _activePresentGeneration = 0;
                _activePresentRenderSequence = 0L;
                _activePresentSequence = 0L;
                _activePresentCameraRevision = 0L;
                _activePresentWidth = 0;
                _activePresentHeight = 0;
                _activePresentStartedTimestamp = 0L;
                _activePresentTask = null;
                _activePresentOutcome = ActivePresentOutcome.Pending;
                _activePresentOutcomeReason = null;
                Volatile.Write(ref _state.ActivePresentToken, 0L);
            }
        }

        if (taskAlreadyCompleted)
        {
            FinalizeClearedPresent(
                presentGeneration,
                renderSequence,
                cameraRevision,
                outcome,
                outcomeReason,
                taskFaulted,
                taskCanceled,
                now);
            if (outcome is not (ActivePresentOutcome.TimedOut or ActivePresentOutcome.Failed)
                && _state.HasDeferredRenderBehindPresent)
            {
                _state.HasDeferredRenderBehindPresent = false;
                _state.NeedsFrameRefresh = true;
            }
            return true;
        }

        Interlocked.Increment(ref _recoveredStalledPresentCount);
        var bridgeSlots = _state.Worker?.CaptureD3D12BridgeSlotTelemetry();
        if (renderSequence > 0L)
        {
            _timeline.MarkOutcome(
                presentGeneration,
                renderSequence,
                SceneFrameOutcomeKind.TimedOut,
                "active-present-watchdog",
                now,
                bridgeSlots);
        }
        _presentationChange?.Fail(new TimeoutException("The compositor did not acknowledge the new scene frame."));
        _state.HasDeferredRenderBehindPresent = false;
        _state.NeedsFrameRefresh = true;
        LogWarningOnce(
            "active-present-watchdog",
            "present-watchdog-timeout",
            $"Scene shader view compositor present timed out after {_activePresentWatchdogTimeoutMs:F0} ms; clearing stale present token to resume rendering.");
        return true;
    }

    public SceneRenderingCoordinator(Scene3DShaderViewSessionState state, ISceneRenderingHost host)
        : this(state, host, shaderSceneCache: null, executionTokenProvider: null)
    {
    }

    public SceneRenderingCoordinator(
        Scene3DShaderViewSessionState state,
        ISceneRenderingHost host,
        ShaderPreviewSceneCache? shaderSceneCache,
        Func<ExecutionContextToken>? executionTokenProvider = null)
        : this(
            state,
            host,
            shaderSceneCache,
            executionTokenProvider,
            timestampProvider: null,
            timestampFrequency: null,
            activePresentWatchdogTimeoutMs: ActivePresentWatchdogTimeoutMs + ActivePresentRecoveryMarginMs,
            enableBackgroundStallMonitor: true)
    {
    }

    internal SceneRenderingCoordinator(
        Scene3DShaderViewSessionState state,
        ISceneRenderingHost host,
        ShaderPreviewSceneCache? shaderSceneCache,
        Func<ExecutionContextToken>? executionTokenProvider,
        Func<long>? timestampProvider,
        long? timestampFrequency,
        double? activePresentWatchdogTimeoutMs = null,
        bool enableBackgroundStallMonitor = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        _state = state;
        _host = host;
        _sessionShaderCache = shaderSceneCache;
        _executionTokenProvider = executionTokenProvider;
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
        _timestampFrequency = timestampFrequency is > 0 ? timestampFrequency.Value : Stopwatch.Frequency;
        _activePresentWatchdogTimeoutMs = activePresentWatchdogTimeoutMs is > 0.0
            ? activePresentWatchdogTimeoutMs.Value
            : ActivePresentWatchdogTimeoutMs + ActivePresentRecoveryMarginMs;
        _timeline = new SceneFrameTimelineRing(256, _timestampProvider, _timestampFrequency);
        _stallMonitor = new ScenePresentStallMonitor(
            _timeline,
            CaptureStallProbeState,
            _timestampProvider,
            _timestampFrequency,
            enableBackgroundTimer: enableBackgroundStallMonitor);
        _frames = new SceneFrameBuilder(state);
        _waves = new SceneShaderWaveExecution(state, LogWarningOnce, shaderSceneCacheProvider: () => _sessionShaderCache);
        _uploads = new SceneIncrementalUploads(
            state,
            host,
            HandleFatalDeviceFailure,
            LogWarningOnce,
            Tick,
            CaptureExecutionToken,
            IsExecutionTokenCurrent);
        _dynamicMeshes = new SceneDynamicMeshUploader(
            state,
            host,
            LogWarningOnce,
            Tick,
            CaptureExecutionToken,
            IsExecutionTokenCurrent);
        _environment = new Scene3DEnvironmentCoordinator(
            state,
            host,
            LogWarningOnce,
            OnEnvironmentFatalDeviceFailure,
            OnEnvironmentUpdateStatus,
            OnEnvironmentTick,
            OnEnvironmentTryReleaseIdleHeaders,
            shaderSceneCacheProvider: () => _sessionShaderCache);
    }

    public Scene3DShaderViewSessionState State => _state;

    public ShaderPreviewSceneCache? SessionShaderCache
    {
        get => _sessionShaderCache;
        set => _sessionShaderCache = value;
    }

    public Func<ExecutionContextToken>? ExecutionTokenProvider
    {
        get => _executionTokenProvider;
        set => _executionTokenProvider = value;
    }

    private ExecutionContextToken CaptureExecutionToken()
    {
        var token = _executionTokenProvider?.Invoke() ?? ExecutionContextToken.Empty;
        _state.ActiveExecutionToken = token;
        return token;
    }

    private bool IsExecutionTokenCurrent(ExecutionContextToken captured)
    {
        if (captured.IsEmpty)
        {
            return true;
        }

        var current = _executionTokenProvider?.Invoke() ?? _state.ActiveExecutionToken;
        if (current.IsEmpty)
        {
            return false;
        }

        return captured.HasTab
            ? ExecutionContextValidator.IsTabCurrent(captured, current)
            : ExecutionContextValidator.IsSessionCurrent(captured, current);
    }

    private void OnEnvironmentFatalDeviceFailure(int generation, string reason)
    {
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        _state.EnvironmentLoading = false;
        HandleFatalDeviceFailure(generation, reason);
    }

    private void OnEnvironmentUpdateStatus(int renderedCount, bool force)
    {
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        if (_state.EnvironmentLoadCompleted)
        {
            _state.EnvironmentLoading = false;
        }

        UpdateStatus(renderedCount, force);
    }

    private void OnEnvironmentTick()
    {
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        if (_state.EnvironmentLoadCompleted)
        {
            _state.EnvironmentLoading = false;
        }

        Tick();
    }

    private void OnEnvironmentTryReleaseIdleHeaders(int generation)
    {
        _state.EnvironmentLoading = false;
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        TryReleaseIdleSessionHeaders(generation);
    }

    public static int MaxPrepConcurrency =>
        Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive: false, Environment.ProcessorCount);

    public static bool ShouldDeferLiveUpdateToArmedRaf(bool rafActive, bool rafScheduled, bool workerRenderBusy) =>
        rafActive && rafScheduled && workerRenderBusy;

    public static bool TryArmRafGeneration(bool rafActive, long currentGeneration, ref long scheduledGeneration)
    {
        if (!rafActive || currentGeneration <= 0 || scheduledGeneration == currentGeneration)
        {
            return false;
        }

        scheduledGeneration = currentGeneration;
        return true;
    }

    public static bool TryConsumeRafCallback(
        bool rafActive,
        long callbackGeneration,
        long currentGeneration,
        ref long scheduledGeneration)
    {
        if (!rafActive || callbackGeneration != currentGeneration)
        {
            if (scheduledGeneration == callbackGeneration)
            {
                scheduledGeneration = 0;
            }
            return false;
        }

        scheduledGeneration = 0;
        return true;
    }

    public static bool CanRecycleWorker(
        bool hasWorker,
        bool workerExited,
        bool deviceFailed,
        ShaderPreviewBackendKind? workerBackendKind,
        ShaderPreviewBackendKind? preferredBackend,
        bool workerOpenGlViewportMatches,
        bool workerUsesVulkanZeroCopy,
        bool workerCreatedWithSharedPresent,
        bool desiredEnableSharedPresent,
        long? workerAdapterLuid,
        long? desiredAdapterLuid)
    {
        if (!hasWorker || workerExited || deviceFailed)
        {
            return false;
        }

        if (workerBackendKind != preferredBackend)
        {
            return false;
        }

        if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
        {
            return workerOpenGlViewportMatches && !workerUsesVulkanZeroCopy;
        }

        if (!workerOpenGlViewportMatches)
        {
            return false;
        }

        if (preferredBackend == ShaderPreviewBackendKind.Vulkan)
        {
            return workerUsesVulkanZeroCopy && workerAdapterLuid == desiredAdapterLuid;
        }

        return !workerUsesVulkanZeroCopy
            && workerCreatedWithSharedPresent == desiredEnableSharedPresent
            && workerAdapterLuid == desiredAdapterLuid;
    }

    public static bool TryReclaimStreamingWaveLohGarbage(
        ref long lastTrimAllocatedBytes,
        long allocationIntervalBytes = Scene3DShaderViewSessionState.WaveLohTrimAllocationIntervalBytes)
    {
        long allocatedNow = GC.GetTotalAllocatedBytes(precise: false);
        long last = Volatile.Read(ref lastTrimAllocatedBytes);
        if (last == 0)
        {
            Volatile.Write(ref lastTrimAllocatedBytes, allocatedNow);
            return false;
        }

        if (allocatedNow - last < allocationIntervalBytes)
        {
            return false;
        }

        Volatile.Write(ref lastTrimAllocatedBytes, allocatedNow);
        BigArrayPool<byte>.TrimLargeBuffers();
        BigArrayPool<System.Numerics.Vector4>.TrimLargeBuffers();
        BigArrayPool<float>.TrimLargeBuffers();
        BigArrayPool<uint>.TrimLargeBuffers();
        return true;
    }

    public static void ReleaseUnpresentedFrame(Scene3DShaderViewWorker worker, Scene3DShaderFrame? frame)
    {
        frame?.D3D12Composition?.Return();
        frame?.ViewportBuffer?.Release(frame);
        frame?.OpenGlPresentPacket?.Release();
        if (frame?.VulkanPresentPacket is { } packet)
        {
            DiscardVulkanFrame(worker, packet);
        }
    }

    public static void DiscardVulkanFrame(Scene3DShaderViewWorker worker, VulkanZeroCopyFramePacket packet)
    {
        try
        {
            Task discard = worker.DiscardVulkanPresentFrameAsync(packet);
            if (!discard.IsCompletedSuccessfully)
            {
                AsyncTaskObserver.Observe(discard, "DiscardVulkanFrame");
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static void NotifyVulkanPresentConsumerCompletedSafe(
        Scene3DShaderViewWorker worker,
        VulkanZeroCopyFramePacket packet,
        bool consumerSignaledExternalSemaphore)
    {
        try
        {
            Task notifyTask = worker.NotifyVulkanPresentConsumerCompletedAsync(packet, consumerSignaledExternalSemaphore);
            if (!notifyTask.IsCompletedSuccessfully)
            {
                AsyncTaskObserver.Observe(notifyTask, "NotifyVulkanPresentConsumerCompleted");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static bool FlushVulkanPresentSlotForFenceConsumerSafe(
        Scene3DShaderViewWorker worker,
        VulkanZeroCopyFramePacket packet)
    {
        try
        {
            var flushTask = worker.FlushVulkanPresentSlotForFenceConsumerAsync(packet);
            if (flushTask.Wait(TimeSpan.FromSeconds(2)))
            {
                return flushTask.IsCompletedSuccessfully && flushTask.Result;
            }
            Logger.Warning("FlushVulkanPresentSlotForFenceConsumer timed out before GPU flush completed; discarding frame safely.");
            AsyncTaskObserver.Observe(flushTask, "FlushVulkanPresentSlotForFenceConsumer");
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(static inner => inner is OperationCanceledException or ObjectDisposedException))
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        return false;
    }

    public void OnShaderViewToggled(bool enabled)
    {
        _state.ShaderEnabledFlag = enabled;
        if (enabled)
        {
            Start();
        }
        else
        {
            Stop();
        }
    }

    public void OnOptionsChanged()
    {
        _state.NeedsFrameRefresh = true;
        Volatile.Write(ref _state.LastRenderedSignature, 0);
        _host.NotifyShaderOptionsChanged();
        UpdateStatus(_state.LastRenderedCount, force: true);
        Tick();
    }

    public void OnLiveUpdateRequested()
    {
        if (_state.IsSuspendedForHiddenTab
            || _state.DeferShaderViewStartDuringSceneLoad
            || !_host.IsShaderViewEnabled
            || !_host.IsSceneModeActive
            || _host.IsClosingOrClosed)
        {
            return;
        }

        var worker = _state.Worker;
        if (ShouldDeferLiveUpdateToArmedRaf(_state.RafActive, _state.IsRafScheduled, worker is { IsRenderBusy: true }))
        {
            worker!.NotifyInteractiveMotion();
            _state.NeedsFrameRefresh = true;
            return;
        }

        worker?.NotifyInteractiveMotion();
        _host.EnsureFrameLoopRunning();
        Tick();
    }

    public void OnSceneResetRequested()
    {
        if (_state.DeferShaderViewStartDuringSceneLoad)
        {
            return;
        }

        Stop();
        if (_host.IsSceneModeActive
            && _host.IsShaderViewEnabled
            && _host.IsShaderViewAvailable
            && !_host.IsClosingOrClosed)
        {
            Start();
        }
    }

    public void SuspendForHiddenTab()
    {
        _presentationChange?.Cancel();
        _retainedImageSnapshot = null;
        _state.IsSuspendedForHiddenTab = true;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        ClearActivePresentForTransition(_state.Generation, SceneFrameOutcomeKind.Canceled, "suspended-hidden-tab");
        _state.HasDeferredRenderBehindPresent = false;
        _state.HasUnconvergedTemporalState = false;
        _state.DeferredPresentRetry = false;
        _state.ConsecutivePresentBusyCount = 0;
        _state.Preparing = false;
        _state.EnvironmentLoading = false;
        _state.DeferredLightmapLoading = false;
        _state.DispatchedFastMeshIndices.Clear();
        _state.RafActive = false;
        _state.RafGeneration++;
        Volatile.Write(ref _state.ScheduledRafGeneration, 0L);

        _host.CancelDeferredPresentRetry();
        _host.StopFrameLoop();
        _state.ReplacePrepCts(null);
        _state.Worker?.ClearPendingWork();
        _host.NativeScenePresentationActive = false;
        _host.IsGpuPreviewHostVisible = false;
        _host.SetOverlayHostVisible(false);
        _host.InvalidatePendingSurfacePresents();

        _state.NeedsFrameRefresh = true;
        if (_state.Snapshot != null && !_state.EnvironmentLoadCompleted)
        {
            _state.HasMoreToPrepare = true;
        }
    }

    public void ResumeAfterHiddenTab()
    {
        if (!_state.IsSuspendedForHiddenTab)
        {
            return;
        }

        _state.IsSuspendedForHiddenTab = false;
        if (_host.IsClosingOrClosed
            || !_host.IsSceneModeActive
            || !_host.IsShaderViewEnabled
            || !_host.IsShaderViewAvailable)
        {
            return;
        }

        _ = CaptureExecutionToken();
        EnsurePrepCtsAndResumeEnvironmentIfNeeded();

        _state.NeedsFrameRefresh = true;
        Volatile.Write(ref _state.LastRenderedSignature, 0);
        _state.Worker?.NotifyCameraCut();
        _host.EnsureFrameLoopRunning();
        Tick();
    }

    public void PauseForSceneTransition()
    {
        _presentationChange?.Cancel();
        _retainedImageSnapshot = null;
        _state.DeferShaderViewStartDuringSceneLoad = true;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        ClearActivePresentForTransition(_state.Generation, SceneFrameOutcomeKind.Canceled, "scene-transition-paused");
        _state.HasDeferredRenderBehindPresent = false;
        _state.HasUnconvergedTemporalState = false;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.DeferredPresentRetry = false;
        _state.ConsecutivePresentBusyCount = 0;
        _state.Preparing = false;
        _state.EnvironmentLoading = false;
        _state.DeferredLightmapLoading = false;
        _state.DispatchedFastMeshIndices.Clear();
        _host.CancelDeferredPresentRetry();
        _host.StopFrameLoop();
        _host.SuspendForHiddenTab();

        _state.ReplacePrepCts(null);
        _state.Worker?.ClearPendingWork();
        _host.SetShaderFrame(null);
        _host.NativeScenePresentationActive = false;
        _host.IsGpuPreviewHostVisible = false;
        _host.SetOverlayHostVisible(false);
        _host.InvalidatePendingSurfacePresents();
    }

    public void BeginSceneTransition() => PauseForSceneTransition();

    public void EndSceneTransition()
    {
        _state.IsSuspendedForHiddenTab = false;
        _state.EnvironmentLoading = false;
        _environmentLoadToken = ExecutionContextToken.Empty;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        if (!_host.IsClosingOrClosed && _host.IsSceneModeActive)
        {
            _host.ResumeAfterHiddenTab();
            if (_host.IsShaderViewEnabled && _host.IsShaderViewAvailable)
            {
                Start();
            }
        }
    }

    public void ResumeAfterAbortedTransition()
    {
        _state.IsSuspendedForHiddenTab = false;
        _state.EnvironmentLoading = false;
        _environmentLoadToken = ExecutionContextToken.Empty;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        if (!_host.IsClosingOrClosed && _host.IsSceneModeActive && _host.CurrentSnapshot != null)
        {
            _host.ResumeAfterHiddenTab();
            if (_host.IsShaderViewEnabled && _host.IsShaderViewAvailable)
            {
                _ = CaptureExecutionToken();
                EnsurePrepCtsAndResumeEnvironmentIfNeeded();
                Start();
            }
            return;
        }

        Stop();
    }

    private void EnsurePrepCtsAndResumeEnvironmentIfNeeded()
    {
        if (_state.Worker == null || _state.Snapshot == null || Volatile.Read(ref _state.PrepCts) != null)
        {
            return;
        }

        var prepToken = _state.ResetPrepToken();
        if (prepToken.IsCancellationRequested)
        {
            return;
        }
        if (_state.AssetSession != null && !_state.EnvironmentLoadCompleted)
        {
            var freshReq = _host.CaptureViewRequest();
            if (freshReq != null && ReferenceEquals(freshReq.Snapshot, _state.Snapshot))
            {
                _environmentLoadToken = _state.ActiveExecutionToken;
                _state.EnvironmentLoading = true;
                _environment.StartEnvironmentLoadAsync(_state.Worker, _state.AssetSession, freshReq, _state.Generation, prepToken, _state.Variants);
            }
        }
    }

    internal async Task PrepareGraphicsChangeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_host.IsClosingOrClosed) throw new OperationCanceledException(token);
        var worker = _state.Worker;
        int generation = _state.Generation;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(ActivePresentWatchdogTimeoutMs));
        try
        {
            await _state.TransitionGate.CurrentTeardownTask.WaitAsync(deadline.Token).ConfigureAwait(true);
            await _host.PrepareGraphicsChangeAsync(worker, deadline.Token).ConfigureAwait(true);
            deadline.Token.ThrowIfCancellationRequested();
            if (generation != _state.Generation || !ReferenceEquals(worker, _state.Worker) || _host.IsClosingOrClosed)
                throw new OperationCanceledException("The scene changed while preparing the renderer.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The previous scene image is still in use. The active renderer was kept.");
        }
    }

    internal async Task ApplyGraphicsConfigurationAsync(ShaderPreviewBackendKind backend, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_host.IsSceneModeActive && _state.Worker != null && !_host.IsShaderViewAvailable)
            throw new InvalidOperationException($"{backend} is unavailable for this scene.");
        if (!_host.IsSceneModeActive || !_host.IsShaderViewEnabled || _state.IsSuspendedForHiddenTab
            || _host.CurrentSnapshot == null)
        {
            ChangeGraphicsConfiguration();
            return;
        }
        if (!_host.IsViewportAvailable || _host.IsRenderingPaused || _host.IsWindowMinimized
            || !IsPresentGenerationCurrent(_state.Generation) || !_host.IsShaderViewAvailable)
            throw new InvalidOperationException("Scene presentation is unavailable.");

        var snapshot = _host.CurrentSnapshot;
        var previousBackend = _state.Worker?.ActiveBackendKind;
        var previousPixels = _host.CaptureViewportSnapshot();
        bool presented = false;
        long started = Stopwatch.GetTimestamp();
        var change = new ScenePresentationChange(backend, _state.LastRealDrawCount + _state.LastFallbackDrawCount > 0);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        string? setting = Environment.GetEnvironmentVariable("ASSETSTUDIO_SHADER_FIRST_FRAME_MS");
        if (!string.IsNullOrEmpty(setting))
        {
            if (!uint.TryParse(setting, out uint milliseconds) || milliseconds is 0 or uint.MaxValue)
                throw new ArgumentException("Invalid ASSETSTUDIO_SHADER_FIRST_FRAME_MS.");
            deadline.CancelAfter(TimeSpan.FromMilliseconds(milliseconds));
        }
        try
        {
            ChangeGraphicsConfiguration(change);
            await change.WaitAsync(TimeSpan.FromMilliseconds(ActivePresentWatchdogTimeoutMs), deadline.Token)
                .ConfigureAwait(true);
            deadline.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(change, _presentationChange) || !ReferenceEquals(snapshot, _host.CurrentSnapshot)
                || !IsPresentGenerationCurrent(_state.PresentedGeneration)
                || _state.Worker is not { } worker || worker.ActiveBackendKind != backend)
                throw new OperationCanceledException("The scene changed before the new renderer was confirmed.");
            presented = true;
            Logger.Debug($"Scene renderer {previousBackend} -> {backend} presented via {worker.ActivePresentationPath}, "
                + $"adapter {worker.DeviceAdapterLuid:X16}, generation {_state.Generation}, "
                + $"frame {_state.LastAppliedRenderSequence}, {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Scene presentation exceeded the configured first frame deadline.");
        }
        finally
        {
            change.Cancel();
            if (ReferenceEquals(change, _presentationChange))
            {
                _presentationChange = null;
                if (!presented && previousPixels != null && !_host.IsClosingOrClosed
                    && ReferenceEquals(snapshot, _host.CurrentSnapshot) && _host.IsSceneModeActive)
                    _host.SetShaderFrame(previousPixels);
            }
        }
    }

    internal void ChangeGraphicsConfiguration(ScenePresentationChange? change = null)
    {
        if (_host.IsClosingOrClosed) return;
        bool suspended = _state.IsSuspendedForHiddenTab;
        bool active = _host.IsSceneModeActive && _host.IsShaderViewEnabled && !suspended;
        if (_state.Worker != null || active) StopCore(false, preservePlayback: active);
        _state.IsSuspendedForHiddenTab = suspended;
        if (active)
        {
            _presentationChange = change;
            StartCore(preservePlayback: true);
        }
    }

    public void Start() => StartCore(preservePlayback: false);

    private void StartCore(bool preservePlayback)
    {
        if (!_host.IsShaderViewAvailable || _host.IsClosingOrClosed)
        {
            _state.ShaderEnabledFlag = false;
            return;
        }

        _state.ShaderEnabledFlag = _host.IsShaderViewEnabled;
        if (!_host.IsSceneModeActive)
        {
            return;
        }

        _state.IsSuspendedForHiddenTab = false;
        _ = CaptureExecutionToken();
        if (preservePlayback) _state.Clock.Start();
        else _state.Clock.Restart();
        _state.DeviceFailed = false;
        Volatile.Write(ref _state.LastRenderedSignature, 0);
        _state.LastCapturedDirtyVersion = -1;
        _state.LastAnimatedRenderTimestamp = 0;
        _state.LastStatusUpdateTimestamp = 0;
        _state.NeedsFrameRefresh = true;
        _state.DeferredPresentRetry = false;
        _state.HasAnimatedVisibleDraws = false;
        _state.LastDisplayMode = _host.GetActiveDisplayMode();
        _host.StartFrameLoop();
        _host.SetGpuHiZActive(true);
        _host.SetShaderViewStatusText("Preparing unified shaders...");
        Tick();

        if (_state.Snapshot == null)
        {
            _host.PostToUi(Tick, Scene3DUiDispatchPriority.Render);
        }
    }

    public void Stop(bool synchronousDispose = false) => StopCore(synchronousDispose, preservePlayback: false);

    private void StopCore(bool synchronousDispose, bool preservePlayback)
    {
        // Only a compositor-owned image or a completed CPU upload can outlive the producer.
        // A shared GL slot must be returned before its viewport is retired.
        bool retain = preservePlayback && _host.CurrentSnapshot is { } snapshot
            && (ReferenceEquals(snapshot, _retainedImageSnapshot)
                || (ReferenceEquals(snapshot, _state.Snapshot) && _state.HasRenderedUnifiedFrame
                    && (_state.Worker?.OpenGlViewport == null || _host.CanRetainViewportPixels)));
        _retainedImageSnapshot = retain ? _host.CurrentSnapshot : null;
        _presentationChange?.Cancel();
        _presentationChange = null;
        _state.IsSuspendedForHiddenTab = false;
        _state.EnvironmentLoading = false;
        _environmentLoadToken = ExecutionContextToken.Empty;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        _state.ShaderEnabledFlag = _host.IsShaderViewEnabled;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        ClearActivePresentForTransition(_state.Generation, SceneFrameOutcomeKind.Canceled, "coordinator-stopped");
        _state.HasDeferredRenderBehindPresent = false;
        _state.HasUnconvergedTemporalState = false;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.DeferredPresentRetry = false;
        _state.ConsecutivePresentBusyCount = 0;
        _host.CancelDeferredPresentRetry();
        _host.StopFrameLoop();
        if (!retain) _host.InvalidatePendingSurfacePresents();

        _state.ReplacePrepCts(null);

        var worker = _state.Worker;
        _state.Worker = null;
        _state.WorkerCreatedWithSharedPresent = false;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerBackendKind = null;
        _state.WorkerAdapterLuid = null;
        var session = _state.AssetSession;
        _state.AssetSession = null;
        bool shouldCompactLoh = !_host.IsSceneModeActive && ShouldRequestLohCompactionOnTeardown(worker, session);

        if (!retain)
        {
            _host.SetShaderFrame(null);
            _host.NativeScenePresentationActive = false;
            _host.IsGpuPreviewHostVisible = false;
            _host.SetOverlayHostVisible(false);
        }
        else if (worker?.OpenGlViewport != null && !_host.CanRetainViewportPixels)
        {
            _host.SetShaderFrame(null);
        }
        Task surfaceReset = retain ? _host.DrainVisibleSurfaceImportsAsync()
            : synchronousDispose ? _host.ResetGpuSurfaceAsync() : _host.ResetGpuSurfaceImportsAsync();
        _host.ClearVulkanZeroCopyCallbacks();
        _host.SetGpuHiZActive(false);
        if (_host.IsSceneModeActive && !_host.IsShaderViewEnabled)
        {
            _host.RequestDeferredGlFallbackSyncIfNeeded();
        }

        _ = TeardownWorkerAndSession(worker, session, surfaceReset, shouldCompactLoh && !synchronousDispose);
        if (!_host.IsSceneModeActive)
        {
            _sessionShaderCache?.ClearReaders();
        }
        _state.ClearSceneState(clearStreamCaches: !_host.IsSceneModeActive);
        if (preservePlayback) _state.Clock.Stop();
        else _state.Clock.Reset();
        _host.SetShaderViewStatusText(string.Empty);
    }

    private Task TeardownWorkerAndSession(
        Scene3DShaderViewWorker? worker,
        Scene3DShaderAssetSession? session,
        Task surfaceReset,
        bool shouldCompactLoh)
    {
        if (worker == null && session == null && surfaceReset.IsCompletedSuccessfully)
            return _state.TransitionGate.CurrentTeardownTask;

        // Invalidate ordinary work immediately, but leave the presentation lane alive
        // until every update accepted by the compositor has queued its acknowledgement.
        return _state.TransitionGate.EnqueueTeardown(
            clearPending: worker != null ? worker.ClearPendingWork : null,
            disposeResources: null,
            awaitCompletion: () => RetirePresentationProducerAsync(surfaceReset, worker, session),
            requestLohCompaction: shouldCompactLoh);
    }

    internal static async Task RetirePresentationProducerAsync(
        Task surfaceReset,
        Scene3DShaderViewWorker? worker,
        Scene3DShaderAssetSession? session)
    {
        try
        {
            await surfaceReset.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A failed release cannot leave the worker detached from its owner.
            Logger.Warning($"Scene surface retirement failed: {ex.Message}");
        }
        finally
        {
            if (worker != null || session != null)
            {
                await Task.Run(async () =>
                {
                    try
                    {
                        if (worker != null)
                        {
                            worker.Dispose();
                            await worker.Completion.ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        session?.Dispose();
                    }
                }).ConfigureAwait(false);
            }
        }
    }

    private bool ShouldRequestLohCompactionOnTeardown(
        Scene3DShaderViewWorker? worker,
        Scene3DShaderAssetSession? session)
    {
        if (worker == null && session == null)
        {
            return false;
        }

        return _state.MaterialStates.Count > 0
            || _state.MeshTiers.Count > 0
            || _state.HasRenderedUnifiedFrame
            || (session != null && session.TotalBundleOpenCount > 0)
            || GC.GetTotalMemory(forceFullCollection: false) >= 128L * 1024 * 1024;
    }

    public bool IsPresentGenerationCurrent(int generation) =>
        generation == _state.Generation
        && !_host.IsClosingOrClosed
        && _host.IsShaderViewEnabled
        && _host.IsSceneModeActive
        && _host.IsCompositeAllowed(_host.GetActiveDisplayMode())
        && !_host.IsMeshDebugModeActive;

    public void WakeDeferredPresentRetryIfNeeded(int generation)
    {
        if (!IsPresentGenerationCurrent(generation))
        {
            return;
        }

        bool needsWake = _state.DeferredPresentRetry
            || _state.NeedsFrameRefresh
            || _state.HasDeferredRenderBehindPresent
            || _state.HasUnconvergedTemporalState
            || _state.ConsecutiveSharedBusyCount > 0
            || (_host.IsViewportAvailable && _host.GetDirtyVersion() != _state.LastCapturedDirtyVersion);
        if (!needsWake)
        {
            return;
        }

        _state.DeferredPresentRetry = false;
        _host.CancelDeferredPresentRetry();
        _host.EnsureFrameLoopRunning();
        Tick();
    }

    public int GetNextFrameLoopDelayMs()
    {
        if (_state.IsSuspendedForHiddenTab
            || _state.DeviceFailed
            || _host.IsClosingOrClosed
            || _host.IsWindowMinimized
            || !_host.IsSceneModeActive
            || !_host.IsShaderViewEnabled
            || !_host.IsViewportAvailable
            || _host.IsRenderingPaused)
        {
            return -1;
        }

        if (!_host.IsCompositeAllowed(_host.GetActiveDisplayMode()) || _host.IsMeshDebugModeActive)
        {
            return -1;
        }

        int navDelayMs = _host.GetNavigationFrameDelayMs();
        if (navDelayMs == 0)
        {
            return 0;
        }

        if (_state.Preparing
            || _state.HasMoreToPrepare
            || _state.UrgentFullMeshUpgrades.Count > 0
            || _state.PendingTransitionSnapshot != null
            || _state.ResizeDebouncer.IsResizePending)
        {
            return 0;
        }

        if (HasActivePresent)
        {
            if (TryRecoverStalledActivePresent())
            {
                return 0;
            }
            return navDelayMs > 0
                ? Math.Min(navDelayMs, ActivePresentCheckIntervalMs)
                : ActivePresentCheckIntervalMs;
        }

        if (_state.Worker is { IsRenderBusy: true })
        {
            return 0;
        }

        if (_state.AssetsChanged
            || _state.NeedsFrameRefresh
            || _state.HasDeferredRenderBehindPresent
            || _state.HasUnconvergedTemporalState
            || _state.DeferredPresentRetry)
        {
            return PendingFrameDelay();
        }

        if (_state.Snapshot == null)
        {
            return _host.CurrentSnapshot != null ? 0 : -1;
        }

        if (!_state.HasRenderedUnifiedFrame)
        {
            return 0;
        }

        if (_host.GetDirtyVersion() != _state.LastCapturedDirtyVersion)
        {
            return 0;
        }

        int bestDelayMs = navDelayMs;
        if (_state.HasAnimatedVisibleDraws)
        {
            double elapsedMs = ElapsedMillisecondsSince(_state.LastAnimatedRenderTimestamp);
            int remainingMs = elapsedMs >= Scene3DShaderViewSessionState.AnimatedIdleIntervalMs
                ? 0
                : Math.Max(1, (int)Math.Ceiling(Scene3DShaderViewSessionState.AnimatedIdleIntervalMs - elapsedMs));
            bestDelayMs = bestDelayMs < 0 ? remainingMs : Math.Min(bestDelayMs, remainingMs);
        }

        return bestDelayMs;
    }

    public bool ShouldKeepFrameLoopAlive() => GetNextFrameLoopDelayMs() >= 0;

    public void OnMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot == null || _host.IsClosingOrClosed || _state.IsSuspendedForHiddenTab)
        {
            return;
        }

        var executionToken = CaptureExecutionToken();
        _host.PostToUi(() =>
        {
            if (_host.IsClosingOrClosed
                || _state.IsSuspendedForHiddenTab
                || !IsExecutionTokenCurrent(executionToken)
                || !_host.IsShaderViewEnabled
                || _state.Worker == null
                || !ReferenceEquals(snapshot, _state.Snapshot)
                || _host.IsMeshStreamingActive)
            {
                return;
            }

            _state.NextPrepItem = 0;
            _state.HasMoreToPrepare = true;
            Tick();
        }, Scene3DUiDispatchPriority.Render);
    }

    public void OnStreamedMeshBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch)
    {
        if (snapshot == null || batch == null || batch.Count == 0 || _host.IsClosingOrClosed || _state.IsSuspendedForHiddenTab)
        {
            return;
        }

        if (!ReferenceEquals(snapshot, _host.CurrentSnapshot)) return;
        var executionToken = CaptureExecutionToken();
        bool workerReadyForSnapshot = _state.Worker != null && ReferenceEquals(_state.Snapshot, snapshot);
        if (!_state.TryFilterAndStageStreamedMeshBatch(snapshot, batch, workerReadyForSnapshot, out var toUpload))
        {
            return;
        }

        _host.PostToUi(() =>
        {
            if (_host.IsClosingOrClosed
                || _state.IsSuspendedForHiddenTab
                || !IsExecutionTokenCurrent(executionToken)
                || !ReferenceEquals(snapshot, _host.CurrentSnapshot)
                || !ReferenceEquals(snapshot, _state.StreamUsageMap?.Snapshot))
            {
                return;
            }

            if (!_host.IsShaderViewEnabled)
            {
                _state.ShaderEnabledFlag = false;
                return;
            }

            if (_state.Worker == null || !ReferenceEquals(snapshot, _state.Snapshot))
            {
                if (workerReadyForSnapshot)
                {
                    _state.StagePendingFastMeshes(snapshot, toUpload);
                }
                Tick();
                if (_state.Worker == null || !ReferenceEquals(snapshot, _state.Snapshot))
                {
                    return;
                }
            }

            var prepToken = _state.GetOrCreatePrepToken();
            _uploads.DispatchFastFallbackMeshUploads(
                _state.Worker,
                toUpload,
                _state.Generation,
                prepToken);
        }, Scene3DUiDispatchPriority.Render);
    }

    internal static string? ResolveDiskPathForActiveScene(
        AssetsManager assetsManager,
        string serializedFileName,
        string? activeSceneSourcePath,
        Func<string, string?> fallbackResolver)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(activeSceneSourcePath)
            && UnityPlayerScope.GetDataDirectory(activeSceneSourcePath) != null)
        {
            if (assetsManager.ProjectIndex.Arena.TryGetSourcePath(serializedFileName, activeSceneSourcePath, null, out var scoped)
                && System.IO.File.Exists(scoped))
            {
                return scoped;
            }

            string? fallback = fallbackResolver(serializedFileName);
            return !string.IsNullOrWhiteSpace(fallback) && UnityPlayerScope.IsSamePlayer(activeSceneSourcePath, fallback)
                ? fallback
                : null;
        }

        return fallbackResolver(serializedFileName);
    }

    private static bool MatchesPlayerScope(SerializedFile sf, string? preferredOriginalPath, string? activeSourcePath)
    {
        string? scope = !string.IsNullOrWhiteSpace(preferredOriginalPath)
            ? preferredOriginalPath
            : activeSourcePath;
        if (string.IsNullOrWhiteSpace(scope) || UnityPlayerScope.GetDataDirectory(scope) == null)
        {
            return true;
        }

        return UnityPlayerScope.IsSamePlayer(scope, sf.originalPath);
    }

    public TerrainData? ResolveTerrainDataEphemeral(string sourceFileName, long pathId)
    {
        if (string.IsNullOrEmpty(sourceFileName) || pathId == 0)
        {
            return null;
        }

        string? activeSourcePath = _host.ActiveSceneSourcePath;
        var files = _host.AssetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, sourceFileName, StringComparison.OrdinalIgnoreCase)
                || !MatchesPlayerScope(sf, preferredOriginalPath: null, activeSourcePath))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(pathId, out var obj) && obj is TerrainData td)
            {
                return td;
            }
        }
        return null;
    }

    public Mesh? ResolveMeshForDebugEphemeral(Scene3DUniqueMesh unique)
    {
        if (unique == null || string.IsNullOrEmpty(unique.MeshSourceFileName) || unique.MeshPathId == 0)
        {
            return null;
        }

        string? preferredPath = unique.MeshOriginalPath;
        string? activeSourcePath = _host.ActiveSceneSourcePath;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Mesh? playerScopedMatch = null;
        var files = _host.AssetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, unique.MeshSourceFileName, StringComparison.OrdinalIgnoreCase)
                || !MatchesPlayerScope(sf, preferredPath, activeSourcePath))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(unique.MeshPathId, out var obj) && obj is Mesh m)
            {
                if (!string.IsNullOrWhiteSpace(preferredPath)
                    && string.Equals(sf.originalPath, preferredPath, pathComparison))
                {
                    return m;
                }
                playerScopedMatch ??= m;
            }
        }
        return playerScopedMatch;
    }

    public async Task<global::AssetStudio.Avalonia.MeshPreviewControl.Scene3DGpuPickOutcome?> PickItemOnGpuAsync(
        global::AssetStudio.Avalonia.MeshPreviewControl.Scene3DGpuPickRequest request,
        CancellationToken cancellationToken)
    {
        var worker = _state.Worker;
        if (worker == null
            || _state.DeviceFailed
            || !ReferenceEquals(_state.Snapshot, request.Snapshot)
            || request.Candidates.Count == 0)
        {
            return null;
        }

        var drawState = GetOrBuildDrawStateSnapshot();
        int generation = _state.Generation;
        var (gpuCandidates, itemsByIndex, unresolvedIndices) = BuildGpuPickCandidates(request, drawState);
        if (gpuCandidates.Count == 0)
        {
            return new global::AssetStudio.Avalonia.MeshPreviewControl.Scene3DGpuPickOutcome(Hit: null, UsedGpuPick: false, UnresolvedCandidateIndices: unresolvedIndices);
        }

        try
        {
            var pickResult = await worker.ScheduleInteractiveAsync(
                renderer => renderer.PickItemAtPixel(
                    gpuCandidates,
                    request.ClickX,
                    request.ClickY,
                    request.ViewportWidth,
                    request.ViewportHeight,
                    request.ViewRightHanded,
                    request.ProjectionOpenGl,
                    request.EyeRightHanded,
                    request.NearPlane,
                    request.FarPlane,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (!_state.AcceptsWave(generation, request.Snapshot, cancellationToken) ||
                !ReferenceEquals(worker, _state.Worker)) return null;
            Scene3DPickHit? hit = null;
            if (pickResult.HasValue && itemsByIndex.TryGetValue(pickResult.Value.ItemIndex, out var hitItem))
            {
                hit = new Scene3DPickHit(hitItem, pickResult.Value.Distance, pickResult.Value.WorldHitRH, UsedTriangleTest: true);
            }

            return new global::AssetStudio.Avalonia.MeshPreviewControl.Scene3DGpuPickOutcome(Hit: hit, UsedGpuPick: true, UnresolvedCandidateIndices: unresolvedIndices);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogWarningOnce("gpu-pick", ex.Message, $"Scene 3D GPU picking fell back to CPU ray picker: {ex.Message}");
            return null;
        }
    }

    private (List<Scene3DGpuPickCandidate> Candidates, Dictionary<int, Scene3DRenderItem> ItemsByIndex, HashSet<int>? Unresolved)
        BuildGpuPickCandidates(global::AssetStudio.Avalonia.MeshPreviewControl.Scene3DGpuPickRequest request, Scene3DShaderDrawStateSnapshot drawState)
    {
        var gpuCandidates = new List<Scene3DGpuPickCandidate>(request.Candidates.Count);
        var itemsByIndex = new Dictionary<int, Scene3DRenderItem>(request.Candidates.Count);
        HashSet<int>? unresolvedIndices = null;
        var environment = request.Snapshot.Environment;
        bool enableFog = _host.EnableSceneFog;
        var (variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind) =
            SceneMaterialVariants.ResolveVariantKeyOptions(
                request.Snapshot,
                backendKind: _state.WorkerBackendKind);
        var pipelineOptions = SceneMaterialVariants.ResolveEffectivePipelineOptions(
            request.Snapshot,
            ResolveActiveCamera(request: null));

        for (int i = 0; i < request.Candidates.Count; i++)
        {
            var cand = request.Candidates[i];
            var item = cand.Item;
            if (item == null || Scene3DEnvironmentCoordinator.ShouldSkipHeightFogItem(environment, item, enableFog, out _))
            {
                continue;
            }

            if (item.IsCollider || !drawState.TryResolveMeshKey(item.Index, item.MeshIndex, out int meshKey))
            {
                unresolvedIndices ??= new HashSet<int>();
                unresolvedIndices.Add(item.Index);
                continue;
            }

            int materialKey = 0;
            bool isFallbackPbr = false;
            int liveKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
            if (drawState.ReadyLiveOverrideMaterials.Contains(liveKey))
            {
                materialKey = liveKey;
                isFallbackPbr = true;
            }
            else if (drawState.Variants.TryGetRealMaterialKey(
                item, drawState.DeclaredLightmaps, request.Uses2DRenderer,
                variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind,
                pipelineOptions,
                out int realMatKey, out _, out _, out _))
            {
                materialKey = realMatKey;
                isFallbackPbr = false;
            }

            bool fallbackDoubleSided = item.IsDoubleSided || item.AlphaMode != 0;
            var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(cand.World);
            gpuCandidates.Add(new Scene3DGpuPickCandidate(
                ItemIndex: item.Index,
                MeshKey: meshKey,
                MaterialKey: materialKey,
                IsFallbackPbr: isFallbackPbr,
                WorldUnity: worldUnity,
                FallbackDoubleSided: fallbackDoubleSided));
            itemsByIndex[item.Index] = item;
        }

        return (gpuCandidates, itemsByIndex, unresolvedIndices);
    }

    public void Tick()
    {
        if (_state.IsSuspendedForHiddenTab
            || !_host.IsShaderViewEnabled
            || _state.DeviceFailed
            || !_host.IsSceneModeActive
            || _host.IsClosingOrClosed
            || _host.IsWindowMinimized
            || !_host.IsViewportAvailable
            || _host.IsRenderingPaused)
        {
            _presentationChange?.Fail(new InvalidOperationException("Scene presentation was interrupted."));
            return;
        }

        TryRecoverStalledActivePresent();

        var activeDisplayMode = _host.GetActiveDisplayMode();
        if (HandleDisplayModeGate(activeDisplayMode))
        {
            _presentationChange?.Fail(new InvalidOperationException("This display mode cannot present a shader frame."));
            return;
        }

        long dirtyVersion = _host.GetDirtyVersion();
        bool showInactiveObjects = _host.ShowInactiveObjects;
        bool needsAnimatedRefresh = _state.HasAnimatedVisibleDraws
            && ElapsedMillisecondsSince(_state.LastAnimatedRenderTimestamp) >= Scene3DShaderViewSessionState.AnimatedIdleIntervalMs;
        bool needsTemporalRefresh = _state.HasUnconvergedTemporalState;
        if (ShouldSkipIdleOrDebouncedTick(dirtyVersion, showInactiveObjects, needsAnimatedRefresh, needsTemporalRefresh))
        {
            return;
        }

        var request = _host.CaptureViewRequest();
        if (request == null || !ReferenceEquals(request.Snapshot, _host.CurrentSnapshot))
        {
            _presentationChange?.Fail(new InvalidOperationException("The active scene is no longer available for presentation."));
            return;
        }

        if (!EnsureWorkerReadyForRequest(request, out var worker, out var session, out bool isNewSnapshot))
        {
            return;
        }

        bool dirtyChanged = isNewSnapshot || dirtyVersion != _state.LastCapturedDirtyVersion;
        bool isImmediateInput = RecordCapturedFrameState(request, dirtyVersion, isNewSnapshot, dirtyChanged, worker);
        var prepToken = _state.GetOrCreatePrepToken();
        int generation = _state.Generation;

        _uploads.SyncLiveOverrideFallbackMaterials(worker, request, generation, prepToken);
        TriggerNextPrepWaveIfNeeded(worker, session, request, showInactiveObjects, generation, prepToken);
        _dynamicMeshes.SyncDynamicMeshes(worker, request, generation, prepToken);

        if (!dirtyChanged && !_state.AssetsChanged && !_state.NeedsFrameRefresh && !needsAnimatedRefresh && !needsTemporalRefresh)
        {
            return;
        }

        DispatchRenderFrame(worker, request, activeDisplayMode, isImmediateInput, needsAnimatedRefresh, needsTemporalRefresh, generation, prepToken);
    }

    private bool HandleDisplayModeGate(Scene3DDisplayMode activeDisplayMode)
    {
        bool meshDebugBlocksComposite = _host.IsMeshDebugModeActive;
        bool displayModeChanged = activeDisplayMode != _state.LastDisplayMode;
        if (!_host.IsCompositeAllowed(activeDisplayMode) || meshDebugBlocksComposite)
        {
            _state.LastDisplayMode = activeDisplayMode;
            _state.NeedsFrameRefresh = true;
            Volatile.Write(ref _state.LastRenderedSignature, 0);
            if (displayModeChanged || meshDebugBlocksComposite || _state.LastRenderedCount != 0 || _state.HasRenderedUnifiedFrame)
            {
                _state.HasRenderedUnifiedFrame = false;
                _host.NativeScenePresentationActive = false;
                _host.SetShaderFrame(null);
                _host.IsGpuPreviewHostVisible = false;
                _host.SetOverlayHostVisible(false);
                UpdateStatus(0, force: false);
            }
            return true;
        }

        if (displayModeChanged)
        {
            _state.LastDisplayMode = activeDisplayMode;
            _state.NeedsFrameRefresh = true;
            Volatile.Write(ref _state.LastRenderedSignature, 0);
        }
        return false;
    }

    private Scene3DCameraInfo? ResolveActiveCamera(Scene3DShaderViewRequest? request)
    {
        var active = _host.ActiveCameraInfo ?? request?.EffectiveLighting?.Camera;
        if (request != null)
        {
            _state.LastActiveCamera = active;
        }
        return active ?? _state.LastActiveCamera;
    }

    private string ResolveEffectivePipelineSignature(Scene3DPreviewSnapshot? snapshot, Scene3DShaderViewRequest? request)
    {
        string hostSignature = _host.EffectivePipelineSignature;
        if (!string.IsNullOrEmpty(hostSignature))
        {
            return hostSignature;
        }

        var activeCamera = ResolveActiveCamera(request);
        bool uses2D = request?.Uses2DRenderer ?? _host.Uses2DRenderer;
        var env = snapshot?.Environment;
        if (env == null)
        {
            return uses2D ? "2d" : "default";
        }

        var urp = env.ResolveUrpSettingsForCamera(activeCamera);
        return string.Concat(
            env.ComputeEffectivePipelineSignature(activeCamera),
            "|2d:", uses2D ? "1" : "0",
            "|rp:", env.ActiveRenderPipeline ?? string.Empty,
            "|camR:", activeCamera?.RendererIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-1",
            "|camP:", ((byte)(activeCamera?.RenderingPath ?? RenderPathKind.Unknown)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "|camHdrp:", activeCamera?.Hdrp is { } ch
                ? $"{ch.SupportedLitShaderMode}:{ch.CameraLitShaderMode}:{(ch.CustomRenderingSettings ? 1 : 0)}:{ch.SubsurfaceSampleBudget}"
                : "-",
            "|urp:", urp is { } u
                ? $"{u.RenderingMode}:{u.DecalTechnique}:{u.DBufferSurfaceData}:{(u.DecalLayers ? 1 : 0)}:{u.DecalNormalBlend}:{(u.SsaoEnabled ? 1 : 0)}"
                : "-");
    }

    private bool HasHostPipelineSignatureMismatch()
    {
        string hostSignature = _host.EffectivePipelineSignature;
        if (!string.IsNullOrEmpty(hostSignature))
        {
            return !string.Equals(_state.PrepEffectivePipelineSignature, hostSignature, StringComparison.Ordinal);
        }

        if (_host.ActiveCameraInfo != null)
        {
            return !string.Equals(
                _state.PrepEffectivePipelineSignature,
                ResolveEffectivePipelineSignature(_state.Snapshot, null),
                StringComparison.Ordinal);
        }

        return false;
    }

    private bool ApplyEffectivePipelineSignatureIfChanged(string effectiveSignature, bool uses2DRenderer)
    {
        string? previous = _state.PrepEffectivePipelineSignature;
        if (string.Equals(previous, effectiveSignature, StringComparison.Ordinal)
            && _state.PrepUses2DRenderer == uses2DRenderer)
        {
            return false;
        }

        _state.PrepEffectivePipelineSignature = effectiveSignature;
        _state.PrepUses2DRenderer = uses2DRenderer;
        if (previous == null)
        {
            return false;
        }

        _state.ResetVariants(preserveKeyCursor: true);
        _state.MaterialStates.Clear();
        _state.AnimatedMaterials.Clear();
        _state.MaterialsRequiringFullMesh.Clear();
        _state.ItemDenseCache = null;
        _state.MaterialMeshIndex = null;
        _state.NextPrepItem = 0;
        _state.HasMoreToPrepare = true;
        _state.DrawStateDirty = true;
        _state.AssetsChanged = true;
        _state.NeedsFrameRefresh = true;
        Volatile.Write(ref _state.LastRenderedSignature, 0);
        return true;
    }

    private bool ShouldSkipIdleOrDebouncedTick(long dirtyVersion, bool showInactiveObjects, bool needsAnimatedRefresh, bool needsTemporalRefresh)
    {
        bool needsMorePrep = !_state.Preparing && (_state.HasMoreToPrepare
            || _state.UrgentFullMeshUpgrades.Count > 0
            || _state.PrepUses2DRenderer != _host.Uses2DRenderer
            || HasHostPipelineSignatureMismatch()
            || (showInactiveObjects && _state.PrepShowInactive != true));
        bool isStreamingActiveBeforeTick = _state.Preparing || needsMorePrep;
        bool streamingRedrawReady = !isStreamingActiveBeforeTick
            || !_state.HasRenderedUnifiedFrame
            || ElapsedMillisecondsSince(_state.LastStreamingRenderTimestamp) >= Scene3DShaderViewSessionState.StreamingRedrawIntervalMs;

        if (_state.Snapshot != null
            && _state.Worker != null
            && dirtyVersion == _state.LastCapturedDirtyVersion
            && !(_state.AssetsChanged && streamingRedrawReady)
            && !_state.NeedsFrameRefresh
            && !needsTemporalRefresh
            && !(needsAnimatedRefresh && streamingRedrawReady)
            && !needsMorePrep)
        {
            if (_state.HasRenderedUnifiedFrame)
            {
                _host.SyncOverlayHostVisibility(allowOverlay: _host.NativeScenePresentationActive, invalidate: false);
            }
            return true;
        }

        if (_state.Worker != null
            && _state.AssetSession != null
            && _state.Snapshot != null
            && ReferenceEquals(_state.Snapshot, _host.CurrentSnapshot)
            && _state.PendingTransitionSnapshot == null)
        {
            var (pendingW, pendingH) = _host.GetPendingTargetPixelSize();
            double nowMs = _timestampProvider() * (1000.0 / _timestampFrequency);
            if (_state.ResizeDebouncer.ShouldDeferResize(pendingW, pendingH, nowMs))
            {
                _state.NeedsFrameRefresh = true;
                _host.EnsureFrameLoopRunning();
                return true;
            }
        }

        return false;
    }

    private bool EnsureWorkerReadyForRequest(
        Scene3DShaderViewRequest request,
        out Scene3DShaderViewWorker worker,
        out Scene3DShaderAssetSession session,
        out bool isNewSnapshot)
    {
        worker = null!;
        session = null!;
        isNewSnapshot = false;

        if (_state.PendingTransitionSnapshot != null
            && ReferenceEquals(request.Snapshot, _state.PendingTransitionSnapshot)
            && _state.PendingTransitionGeneration == _state.Generation)
        {
            return false;
        }

        var existingWorker = _state.Worker;
        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        bool isOpenGlPrimary = preferredBackend == ShaderPreviewBackendKind.OpenGL;
        bool isNativeD3D11Primary = preferredBackend == ShaderPreviewBackendKind.Direct3D11;
        if (existingWorker == null && isOpenGlPrimary && !_host.IsViewportAvailable)
        {
            return false;
        }

        bool backendChanged = existingWorker != null && _state.WorkerBackendKind != preferredBackend;
        bool zeroCopyUpgradedAfterGlInit = existingWorker != null
            && !isOpenGlPrimary
            && preferredBackend is not (ShaderPreviewBackendKind.Vulkan or ShaderPreviewBackendKind.Direct3D12)
            && !_state.WorkerUsesVulkanZeroCopy
            && !isNativeD3D11Primary
            && _host.SupportsZeroCopyD3D11Interop
            && (!_state.WorkerCreatedWithSharedPresent
                || _state.WorkerAdapterLuid != _host.PreferredD3D11AdapterLuid);

        if (existingWorker == null
            || _state.AssetSession == null
            || !ReferenceEquals(request.Snapshot, _state.Snapshot)
            || backendChanged
            || (isOpenGlPrimary && !ReferenceEquals(existingWorker.OpenGlViewport, _host.SharedOpenGlViewport))
            || zeroCopyUpgradedAfterGlInit)
        {
            isNewSnapshot = true;
            ResetWorkerForNewSnapshot(request);
            existingWorker = _state.Worker;
            if (existingWorker == null || _state.AssetSession == null)
            {
                return false;
            }
        }

        worker = existingWorker;
        session = _state.AssetSession!;
        return true;
    }

    private bool RecordCapturedFrameState(
        Scene3DShaderViewRequest request,
        long dirtyVersion,
        bool isNewSnapshot,
        bool dirtyChanged,
        Scene3DShaderViewWorker worker)
    {
        bool occluderDirtyFromWave = _state.PendingOccluderDirtyFromWave;
        _state.PendingOccluderDirtyFromWave = false;
        bool gpuOcclusionChanged = isNewSnapshot || request.EnableGpuOcclusionCulling != _state.LastCapturedGpuOcclusion;
        bool cameraOrViewportChanged = isNewSnapshot
            || request.ViewRightHanded != _state.LastCapturedView
            || request.ProjectionOpenGl != _state.LastCapturedProj
            || request.PixelWidth != _state.LastCapturedWidth
            || request.PixelHeight != _state.LastCapturedHeight;
        bool overrideVersionChanged = isNewSnapshot || request.OverrideVersion != _state.LastCapturedOverrideVersion;
        bool isImmediateInput = isNewSnapshot
            || _state.NeedsFrameRefresh
            || !_state.HasRenderedUnifiedFrame
            || cameraOrViewportChanged
            || gpuOcclusionChanged
            || overrideVersionChanged
            || (dirtyChanged && !occluderDirtyFromWave);

        if (cameraOrViewportChanged || (dirtyChanged && !occluderDirtyFromWave && _host.IsWalkModeActive))
        {
            worker.NotifyInteractiveMotion();
        }

        if (isImmediateInput || dirtyChanged || cameraOrViewportChanged || overrideVersionChanged)
        {
            long nowTs = _timestampProvider();
            long nextCameraRevision = Interlocked.Increment(ref _cameraRevision);
            Volatile.Write(ref _lastInputTimestamp, nowTs);
            if (CanRenderUnifiedContent())
            {
                _stallMonitor.NotifyPendingInput(_state.Generation, nextCameraRevision, nowTs);
            }
        }

        _state.LastCapturedDirtyVersion = dirtyVersion;
        _state.LastCapturedOverrideVersion = request.OverrideVersion;
        _state.LastCapturedView = request.ViewRightHanded;
        _state.LastCapturedProj = request.ProjectionOpenGl;
        _state.LastCapturedWidth = request.PixelWidth;
        _state.LastCapturedHeight = request.PixelHeight;
        _state.LastCapturedGpuOcclusion = request.EnableGpuOcclusionCulling;

        if (overrideVersionChanged && !_state.HasMoreToPrepare && HasUnpreparedActivatedItem(request))
        {
            _state.HasMoreToPrepare = true;
        }

        RequeueDeferredFastMeshes(request.Snapshot);

        return isImmediateInput;
    }

    private void RequeueDeferredFastMeshes(Scene3DPreviewSnapshot snapshot)
    {
        if (_state.IsPendingFastMeshUnderPressure)
        {
            return;
        }

        var deferred = _state.DrainDeferredPendingFastMeshIndices(snapshot);
        if (deferred.Length == 0)
        {
            return;
        }

        for (int i = 0; i < deferred.Length; i++)
        {
            int meshIdx = deferred[i];
            var tier = _state.MeshTiers.GetValueOrDefault(meshIdx, Scene3DShaderMeshTier.None);
            if (tier is Scene3DShaderMeshTier.None or Scene3DShaderMeshTier.FastUploaded)
            {
                _state.UrgentFullMeshUpgrades.Add(meshIdx);
            }
        }
        _state.HasMoreToPrepare = true;
    }

    private void TriggerNextPrepWaveIfNeeded(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        bool showInactiveObjects,
        int generation,
        CancellationToken prepToken)
    {
        string effectiveSignature = ResolveEffectivePipelineSignature(request.Snapshot, request);
        bool pipelineChanged = ApplyEffectivePipelineSignatureIfChanged(effectiveSignature, request.Uses2DRenderer);
        if (!_state.DeferredLightmapLoading && _state.DeferredInactiveLightmaps is { Count: > 0 } deferred)
        {
            if (showInactiveObjects)
            {
                _environment.StartDeferredLightmapsAsync(worker, session, deferred, generation, prepToken);
            }
            else if (request.ActivatedItems is { Count: > 0 } activated)
            {
                var needed = SceneLightmapPlanner.TakeActivatedLightmaps(deferred, activated);
                if (needed != null) _environment.StartDeferredLightmapsAsync(worker, session, needed, generation, prepToken);
            }
        }
        bool shouldStartPrepWave = !_state.Preparing
            && (_state.HasMoreToPrepare
                || _state.UrgentFullMeshUpgrades.Count > 0
                || pipelineChanged
                || (showInactiveObjects && _state.PrepShowInactive != true));
        if (shouldStartPrepWave)
        {
            TryStartNextPrepWave(worker, session, request, showInactiveObjects, generation, prepToken);
        }
    }

    private void DispatchRenderFrame(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode activeDisplayMode,
        bool isImmediateUserOrCameraInput,
        bool needsAnimatedRefresh,
        bool needsTemporalRefresh,
        int generation,
        CancellationToken prepToken)
    {
        TryRecoverStalledActivePresent();
        if (HasActivePresent)
        {
            _state.HasDeferredRenderBehindPresent = true;
            _state.NeedsFrameRefresh = true;
            return;
        }

        // Only pace submissions. Preparation and the presentation watchdog must
        // continue running independently of the requested frame interval.
        if (PendingFrameDelay() > 0)
        {
            _state.NeedsFrameRefresh = true;
            return;
        }
        bool isStreamingActive = _state.Preparing || _state.HasMoreToPrepare || _state.UrgentFullMeshUpgrades.Count > 0;
        if (!Scene3DShaderWavePlanner.ShouldScheduleRender(
                isStreamingActive,
                isImmediateUserOrCameraInput,
                _state.HasRenderedUnifiedFrame,
                worker.IsRenderBusy,
                ElapsedMillisecondsSince(_state.LastStreamingRenderTimestamp)))
        {
            return;
        }

        var drawState = GetOrBuildDrawStateSnapshot();
        bool canRenderUnified = drawState.HasAnyRenderablePair || _state.HasSkybox || _state.HasRenderedUnifiedFrame;
        if (!canRenderUnified)
        {
            _stallMonitor.Reset(_state.Generation);
            if (!isStreamingActive && !_state.EnvironmentLoading && !_state.DeferredLightmapLoading)
                _presentationChange?.Fail(new InvalidOperationException("No drawable scene content was prepared."));
            Volatile.Write(ref _state.LastRenderedSignature, 0);
            _state.AssetsChanged = false;
            _state.NeedsFrameRefresh = false;
            _state.HasAnimatedVisibleDraws = false;
            _state.HasUnconvergedTemporalState = false;
            UpdateStatus(0, force: false);
            return;
        }

        bool forceRender = _state.AssetsChanged || _state.NeedsFrameRefresh || needsAnimatedRefresh || needsTemporalRefresh;
        if (_state.NeedsFrameRefresh)
        {
            Volatile.Write(ref _state.LastRenderedSignature, 0);
        }
        _state.AssetsChanged = false;
        _state.NeedsFrameRefresh = false;
        _state.HasDeferredRenderBehindPresent = false;
        long nowTs = _timestampProvider();
        _state.LastStreamingRenderTimestamp = nowTs;
        if (needsAnimatedRefresh)
        {
            _state.LastAnimatedRenderTimestamp = nowTs;
        }

        bool enableShadows = _host.EnableShadows;
        bool enableSkybox = _host.EnableSkybox;
        bool enableFog = _host.EnableSceneFog;
        bool allowSharedPresent = _state.WorkerBackendKind == ShaderPreviewBackendKind.OpenGL
            ? worker.OpenGlViewport != null
            : _state.WorkerCreatedWithSharedPresent;
        bool requireVulkanPresent = _state.WorkerUsesVulkanZeroCopy;

        long renderSequence = ++_state.RenderSequence;
        long cameraRevision = Volatile.Read(ref _cameraRevision);
        long inputTs = Volatile.Read(ref _lastInputTimestamp);
        _timeline.BeginFrame(generation, renderSequence, cameraRevision, request.PixelWidth, request.PixelHeight, inputTs, nowTs);
        _state.ResizeDebouncer.MarkRenderScheduled(
            request.PixelWidth,
            request.PixelHeight,
            nowTs * (1000.0 / _timestampFrequency));
        float time = (float)_state.Clock.Elapsed.TotalSeconds;
        var renderedViewProj = request.ViewRightHanded * request.ProjectionOpenGl;

        Task<Scene3DShaderRenderOutcome> renderTask = requireVulkanPresent
            ? worker.ScheduleVulkanSceneRenderAsync(
                request.PixelWidth,
                request.PixelHeight,
                (renderer, renderToken) => _frames.BuildAndRenderFrame(
                    renderer, request, drawState, activeDisplayMode,
                    enableShadows, enableSkybox, enableFog, allowSharedPresent,
                    forceRender, time, renderToken, requireVulkanPresent),
                prepToken)
            : worker.ScheduleViewportRender(generation, renderSequence, request.PixelWidth, request.PixelHeight,
                (renderer, renderToken) => _frames.BuildAndRenderFrame(
                    renderer, request, drawState, activeDisplayMode,
                    enableShadows, enableSkybox, enableFog, allowSharedPresent,
                    forceRender || worker.RequiresViewportRedraw, time, renderToken, requireVulkanPresent),
                prepToken);

        var renderExecutionToken = CaptureExecutionToken();
        renderTask.ContinueWith(
            task =>
            {
                if (task.IsCanceled)
                {
                    _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Canceled, "render-canceled", _timestampProvider());
                    return;
                }
                var fault = task.Exception;
                if (_host.IsClosingOrClosed)
                {
                    if (task.IsCompletedSuccessfully) ReleaseUnpresentedFrame(worker, task.Result.Frame);
                    if (fault != null)
                    {
                        LogUnexpectedRenderFault(fault);
                    }
                    return;
                }

                try
                {
                    _host.PostToUi(
                        () => HandleRenderTaskCompletion(task, worker, generation, renderSequence, cameraRevision, renderedViewProj, renderExecutionToken),
                        Scene3DUiDispatchPriority.Render);
                }
                catch (Exception ex)
                {
                    if (task.IsCompletedSuccessfully) ReleaseUnpresentedFrame(worker, task.Result.Frame);
                    if (fault != null)
                    {
                        LogUnexpectedRenderFault(fault);
                    }
                    if (ex is not OperationCanceledException and not ObjectDisposedException)
                    {
                        Logger.Warning($"Failed to post scene shader render completion to UI: {ex.Message}");
                    }
                }
            },
            TaskScheduler.Default);
    }

    private static void LogUnexpectedRenderFault(AggregateException aggregate)
    {
        var flattened = aggregate.Flatten();
        for (int i = 0; i < flattened.InnerExceptions.Count; i++)
        {
            var inner = flattened.InnerExceptions[i];
            if (inner is OperationCanceledException
                or ObjectDisposedException
                or OpenGlPreviewDevice.OpenGlPresentBusyException
                or VulkanPresentBusyException
                or D3D11SharedPresentBusyException)
            {
                continue;
            }

            Logger.Warning($"Scene shader render task failed: {inner.Message}");
        }
    }

    private void HandleRenderTaskCompletion(
        Task<Scene3DShaderRenderOutcome> task,
        Scene3DShaderViewWorker worker,
        int generation,
        long renderSequence,
        long cameraRevision,
        Matrix4x4 renderedViewProj,
        ExecutionContextToken executionToken)
    {
        if (!ReferenceEquals(worker, _state.Worker)
            || _state.IsSuspendedForHiddenTab
            || generation != _state.Generation
            || _host.IsClosingOrClosed
            || !_host.IsShaderViewEnabled
            || !IsExecutionTokenCurrent(executionToken))
        {
            if (task.IsCompletedSuccessfully) ReleaseUnpresentedFrame(worker, task.Result.Frame);
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.DroppedStaleGeneration, "stale-generation", _timestampProvider());
            return;
        }

        if (task.IsCompletedSuccessfully)
        {
            ApplyRenderedFrameOutcome(task.Result, worker, generation, renderSequence, cameraRevision, renderedViewProj);
        }
        else if (task.Exception != null)
        {
            var failure = SceneRenderFailure.FindDeviceError(task.Exception) ?? task.Exception.GetBaseException();
            if (AcceptRenderFailure(_state, generation, renderSequence, failure))
                HandleRenderTaskFailure(failure, generation, renderSequence);
            else
                _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.DroppedStaleGeneration, "stale-failure", _timestampProvider());
        }
    }

    internal static bool AcceptRenderFailure(Scene3DShaderViewSessionState state, int generation,
        long sequence, Exception failure)
    {
        if (generation != state.Generation) return false;
        if (sequence < state.LastAppliedRenderSequence)
            return Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(failure);
        // Multiple tickets can expire in one poll, and UI callbacks may arrive
        // out of order. None of those frames belongs to the recovery they armed.
        if (state.VulkanReadbackRecovery is { } recovery && recovery.Generation == generation &&
            sequence <= recovery.CoveredThrough && state.WorkerBackendKind == ShaderPreviewBackendKind.Vulkan &&
            !state.WorkerUsesVulkanZeroCopy &&
            failure is VulkanPresentBusyException or Scene3DShaderViewWorker.ViewportTransferException { InnerException: TimeoutException })
            return false;
        if (failure is Scene3DShaderViewWorker.ViewportTransferException transfer)
        {
            // The render signature was recorded before the deferred copy completed.
            // Leave newer work intact and allow the failed image to be requested again.
            Interlocked.CompareExchange(ref state.LastRenderedSignature, 0, transfer.Signature);
        }
        return true;
    }

    private void ApplyRenderedFrameOutcome(
        Scene3DShaderRenderOutcome outcome,
        Scene3DShaderViewWorker worker,
        int generation,
        long renderSequence,
        long cameraRevision,
        Matrix4x4 renderedViewProj)
    {
        if (renderSequence < _state.LastAppliedRenderSequence)
        {
            ReleaseUnpresentedFrame(worker, outcome.Frame);
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Superseded, "superseded-sequence", _timestampProvider());
            return;
        }

        _state.HasAnimatedVisibleDraws = outcome.HasAnimatedDraw;
        _state.HasUnconvergedTemporalState = outcome.HasUnconvergedTemporalState;
        if (outcome.HasAnimatedDraw && !outcome.Skipped)
        {
            _state.LastAnimatedRenderTimestamp = _timestampProvider();
        }

        if (outcome.Skipped)
        {
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.SkippedUnchanged, "unchanged-signature", _timestampProvider());
            _stallMonitor.NotifyProgress(generation, cameraRevision, stillHasPendingPresent: HasActivePresent, _timestampProvider());
            if (outcome.HasUnconvergedTemporalState)
            {
                _host.EnsureFrameLoopRunning();
            }
            RetriggerIfDirtyAndIdle(worker);
            return;
        }

        var frame = outcome.Frame;
        var composeDiag = worker.CaptureLastComposeDiagnostics();
        bool preferBridgeComposeDiag = frame?.D3D12Composition != null && composeDiag.StartTimestamp > 0;
        long composeStart = preferBridgeComposeDiag
            ? composeDiag.StartTimestamp
            : (outcome.CopyComposeStartTimestamp > 0 ? outcome.CopyComposeStartTimestamp : composeDiag.StartTimestamp);
        long composeEnd = preferBridgeComposeDiag
            ? composeDiag.EndTimestamp
            : (outcome.CopyComposeEndTimestamp > 0 ? outcome.CopyComposeEndTimestamp : composeDiag.EndTimestamp);
        ulong gpuSubmission = preferBridgeComposeDiag && composeDiag.Submission != 0
            ? composeDiag.Submission
            : (outcome.GpuSubmission != 0 ? outcome.GpuSubmission : composeDiag.Submission);
        _timeline.MarkRenderCompleted(
            generation,
            renderSequence,
            outcome.RenderStartTimestamp,
            outcome.RenderEndTimestamp,
            outcome.GpuFrameId,
            gpuSubmission,
            copyComposeStartTimestamp: composeStart,
            copyComposeEndTimestamp: composeEnd,
            bridgeReadyFence: frame?.D3D12Composition?.Ready ?? 0UL,
            presentSlot: frame?.D3D12Composition?.Slot ?? frame?.PresentSlotIndex ?? -1);

        bool preparing = _state.Preparing || _state.HasMoreToPrepare || _state.EnvironmentLoading;
        if (frame == null && preparing)
        {
            // A provisional empty draw list is not a submission to the viewport.
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.SkippedUnchanged, "provisional-empty-preparing", _timestampProvider());
            RetriggerIfDirtyAndIdle(worker);
            return;
        }
        bool sharedViewport = worker.OpenGlViewport is { IsActive: true } viewport
            && ReferenceEquals(viewport, _host.SharedOpenGlViewport);
        if (worker.CompositionGeneration != frame?.D3D12Composition?.Device ||
            frame?.D3D12Composition is { } bridge && (bridge.Id.Generation != generation ||
                bridge.Id.Sequence != renderSequence || bridge.Adapter != worker.DeviceAdapterLuid)
            || worker.ActiveBackendKind != _state.WorkerBackendKind
            || !ScenePresentationChange.HasPayload(frame, worker.ActiveBackendKind, _host.IsViewportAvailable, sharedViewport))
        {
            ReleaseUnpresentedFrame(worker, frame);
            var reason = $"No valid {worker.ActivePresentationPath} image was supplied by {worker.ActiveBackendKind}.";
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.DroppedInvalidPayload, reason, _timestampProvider());
            _presentationChange?.Fail(new InvalidOperationException(reason));
            LogWarningOnce("present-payload", reason, reason);
            return;
        }
        if (!_host.IsCompositeAllowed(_host.GetActiveDisplayMode())
            || _host.IsMeshDebugModeActive
            || _host.GetPendingTargetPixelSize() != (frame!.Width, frame.Height)
            || (frame.VulkanPresentPacket is { } packet && !_host.IsRequestedVulkanSize(packet)))
        {
            ReleaseUnpresentedFrame(worker, frame);
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.DroppedResizeMismatch, "resize-or-display-mode-mismatch", _timestampProvider());
            _state.NeedsFrameRefresh = true;
            _host.EnsureFrameLoopRunning();
            return;
        }

        if (_presentationChange is { } candidate && !candidate.CanPresentContent(
            frame.RenderedItemIndices.Count, preparing))
        {
            ReleaseUnpresentedFrame(worker, frame);
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.DroppedInvalidPayload, "empty-geometry-switch", _timestampProvider());
            return;
        }
        _state.LastAppliedRenderSequence = renderSequence;
        _state.VulkanReadbackRecovery = null;
        _state.ConsecutiveSharedBusyCount = 0;
        _state.ConsecutivePresentBusyCount = 0;
        _state.DeferredPresentRetry = false;
        _host.CancelDeferredPresentRetry();
        worker.RecordViewportReadback(frame);
        _state.HasRenderedUnifiedFrame = true;
        _state.LastRealDrawCount = outcome.RealDrawCount;
        _state.LastFallbackDrawCount = outcome.FallbackDrawCount;

        PresentRenderedFrame(frame, worker, generation, renderSequence, cameraRevision, renderedViewProj);
        UpdateStatus(frame.RenderedItemIndices.Count, force: false);
        if (outcome.HasUnconvergedTemporalState || outcome.HasAnimatedDraw)
        {
            _host.EnsureFrameLoopRunning();
        }
        RetriggerIfDirtyAndIdle(worker);
    }

    internal void PresentRenderedFrame(
        Scene3DShaderFrame frame,
        Scene3DShaderViewWorker? worker,
        int generation,
        long renderSequence,
        long cameraRevision,
        Matrix4x4 renderedViewProj)
    {
        _presentationChange?.Submitted();
        if (frame.SharedPresentHandle != 0 || frame.D3D12Composition != null)
        {
            PrepareNativeHostVisibility(generation);
            long presentSeq = ++_state.LatestD3D11PresentSeq;
            int slot = frame.D3D12Composition?.Slot ?? frame.PresentSlotIndex;
            ulong readyFence = frame.D3D12Composition?.Ready ?? 0UL;
            long presentToken = BeginActivePresent(generation, renderSequence, presentSeq, cameraRevision, frame.Width, frame.Height);
            _timeline.MarkPresentSubmitted(generation, renderSequence, presentSeq, slot, readyFence, _timestampProvider());
            Task presentTask;
            try
            {
                presentTask = frame.D3D12Composition is { } bridge
                    ? PresentCompositionCopyAsync(frame, bridge, generation, presentSeq)
                    : _host.PresentD3D11FrameAsync(frame, worker?.DeviceAdapterLuid, generation, presentSeq);
            }
            catch (Exception ex)
            {
                frame.D3D12Composition?.Return();
                MarkActivePresentFailedForSyncThrow(presentToken, generation, renderSequence, ex.Message);
                CompleteInFlightPresent(presentToken, generation, renderSequence, cameraRevision, postWakeIfNeeded: false, taskFaulted: true, taskCanceled: false);
                throw;
            }
            ObserveInFlightPresentTaskCore(presentTask, presentToken, generation, renderSequence, cameraRevision, "PresentD3D11Frame");
        }
        else if (frame.VulkanPresentPacket is { IsZeroCopy: true } vulkanPacket && worker != null)
        {
            PrepareNativeHostVisibility(generation);
            long presentSeq = ++_state.LatestVulkanPresentSeq;
            long presentToken = BeginActivePresent(generation, renderSequence, presentSeq, cameraRevision, frame.Width, frame.Height);
            _timeline.MarkPresentSubmitted(generation, renderSequence, presentSeq, vulkanPacket.SlotIndex, 0UL, _timestampProvider());
            Task presentTask;
            try
            {
                presentTask = _host.PresentVulkanFrameAsync(vulkanPacket, worker, generation, presentSeq);
            }
            catch (Exception ex)
            {
                MarkActivePresentFailedForSyncThrow(presentToken, generation, renderSequence, ex.Message);
                CompleteInFlightPresent(presentToken, generation, renderSequence, cameraRevision, postWakeIfNeeded: false, taskFaulted: true, taskCanceled: false);
                throw;
            }
            ObserveInFlightPresentTaskCore(presentTask, presentToken, generation, renderSequence, cameraRevision, "PresentVulkanFrame");
        }
        else
        {
            long now = _timestampProvider();
            _timeline.MarkPresentSubmitted(generation, renderSequence, renderSequence, -1, 0UL, now);
            _host.NativeScenePresentationActive = false;
            if (_presentationChange is { } change && worker != null)
                ObserveViewportDraw(change, worker, generation, frame, _state.LastAppliedRenderSequence);
            _host.SetShaderFrame(frame, renderedViewProj);
            _timeline.MarkPresentCompleted(generation, renderSequence, _timestampProvider());
            Volatile.Write(ref _lastPresentedCameraRevision, Math.Max(Volatile.Read(ref _lastPresentedCameraRevision), cameraRevision));
            _stallMonitor.NotifyProgress(generation, cameraRevision, stillHasPendingPresent: HasActivePresent, _timestampProvider());
            if (_presentationChange != null) return;
            _retainedImageSnapshot = null;
            if (_host.IsGpuPreviewHostVisible)
            {
                _host.IsGpuPreviewHostVisible = false;
            }
            _host.SyncOverlayHostVisibility(allowOverlay: false);
        }
    }

    private async Task PresentCompositionCopyAsync(Scene3DShaderFrame frame, D3D12PreviewDevice.CompositionPacket bridge,
        int generation, long sequence)
    {
        try
        {
            var output = frame with
            {
                SharedPresentHandle = bridge.SharedHandle,
                PresentSlotIndex = bridge.Slot
            };
            await _host.PresentD3D11FrameAsync(output, bridge.Adapter, generation, sequence).ConfigureAwait(true);
        }
        finally { bridge.Return(); }
    }

    private void ObserveViewportDraw(ScenePresentationChange change, Scene3DShaderViewWorker worker,
        int generation, Scene3DShaderFrame frame, long sequence)
    {
        int width = frame.Width, height = frame.Height;
        frame.ObserveViewportDraw(drawn => _host.PostToUi(() =>
        {
            if (!ReferenceEquals(change, _presentationChange) || !ReferenceEquals(worker, _state.Worker)
                || !IsPresentGenerationCurrent(generation)
                || !ScenePresentationChange.IsCurrent(generation, _state.Generation, sequence,
                    _state.LastAppliedRenderSequence, width, height, _host.GetPendingTargetPixelSize())) return;
            if (!drawn || !_host.IsViewportAvailable || (worker.OpenGlViewport is { } viewport
                && (!viewport.IsActive || !ReferenceEquals(viewport, _host.SharedOpenGlViewport))))
            {
                change.Fail(new InvalidOperationException($"{worker.ActivePresentationPath} could not display the scene."));
                return;
            }
            _host.IsGpuPreviewHostVisible = false;
            _host.SyncOverlayHostVisibility(allowOverlay: false);
            _state.PresentedGeneration = generation;
            _retainedImageSnapshot = null;
            change.Confirm(worker.ActiveBackendKind);
        }, Scene3DUiDispatchPriority.Render));
    }

    internal bool IsNativeFrameCurrent(int generation, long sequence, long latest, int width, int height) =>
        IsPresentGenerationCurrent(generation) && !_state.IsSuspendedForHiddenTab
        && ScenePresentationChange.IsCurrent(generation, _state.Generation, sequence, latest,
            width, height, _host.GetPendingTargetPixelSize());

    internal void ConfirmNativePresentation(int generation, long presentSequence = 0)
    {
        if (_state.Worker is { ActiveBackendKind: ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12 } d3d)
            d3d.ConfirmD3D11SurfaceUpdate();
        if (_retainedImageSnapshot != null)
        {
            _retainedImageSnapshot = null;
            _host.NativeScenePresentationActive = true;
            _host.SetShaderFrame(null);
        }

        bool matchedActivePresent = false;
        lock (_presentLock)
        {
            if (_activePresentToken != 0L
                && _activePresentGeneration == generation
                && (presentSequence == 0L || _activePresentSequence == presentSequence))
            {
                _activePresentOutcome = ActivePresentOutcome.Confirmed;
                _activePresentOutcomeReason = null;
                matchedActivePresent = true;
            }
        }

        _state.PresentedGeneration = generation;
        _presentationChange?.Confirm(_state.Worker?.ActiveBackendKind);
        if (!matchedActivePresent && generation == _state.Generation)
        {
            long now = _timestampProvider();
            long rev = Math.Max(Volatile.Read(ref _lastPresentedCameraRevision), Volatile.Read(ref _cameraRevision));
            Volatile.Write(ref _lastPresentedCameraRevision, rev);
            _stallMonitor.NotifyProgress(generation, rev, stillHasPendingPresent: HasActivePresent, now);
        }
    }

    internal void ReportPresentationFailure(
        Exception failure,
        string operation,
        string key,
        string message,
        int generation = 0,
        long presentSequence = 0)
    {
        bool isTimeout = failure is TimeoutException;
        string reason = string.IsNullOrWhiteSpace(key) ? operation : key;
        int activeGen = 0;
        long renderSeq = 0L;
        lock (_presentLock)
        {
            if (_activePresentToken != 0L
                && (generation == 0 || _activePresentGeneration == generation)
                && (presentSequence == 0L || _activePresentSequence == presentSequence))
            {
                _activePresentOutcome = isTimeout ? ActivePresentOutcome.TimedOut : ActivePresentOutcome.Failed;
                _activePresentOutcomeReason = reason;
                _lastNonSuccessPresentToken = _activePresentToken;
                activeGen = _activePresentGeneration;
                renderSeq = _activePresentRenderSequence;
            }
        }

        if (renderSeq > 0L)
        {
            _timeline.MarkOutcome(
                activeGen,
                renderSeq,
                isTimeout ? SceneFrameOutcomeKind.TimedOut : SceneFrameOutcomeKind.Faulted,
                reason,
                _timestampProvider(),
                _state.Worker?.CaptureD3D12BridgeSlotTelemetry());
        }

        _presentationChange?.Fail(failure);
        LogWarningOnce(operation, key, message);
    }

    internal void ReportTransientPresentTimeout(
        int generation,
        long presentSequence,
        Task? inFlightCompositorTask,
        Exception timeoutException)
    {
        Interlocked.Increment(ref _transientPresentTimeoutCount);
        var bridgeSlots = _state.Worker?.CaptureD3D12BridgeSlotTelemetry();
        long renderSeq;
        lock (_presentLock)
        {
            if (_activePresentToken != 0L
                && _activePresentGeneration == generation
                && _activePresentSequence == presentSequence)
            {
                _activePresentOutcome = ActivePresentOutcome.TimedOut;
                _activePresentOutcomeReason = "compositor-deferred-timeout";
                _lastNonSuccessPresentToken = _activePresentToken;
                renderSeq = _activePresentRenderSequence;
            }
            else
            {
                renderSeq = _state.LastAppliedRenderSequence;
            }
        }
        if (renderSeq > 0L)
        {
            _timeline.MarkOutcome(
                generation,
                renderSeq,
                SceneFrameOutcomeKind.TimedOut,
                "compositor-deferred-timeout",
                _timestampProvider(),
                bridgeSlots);
        }
        _presentationChange?.TransportBusy();
        LogWarningOnce(
            "d3d11-present-timeout",
            "deferred-timeout",
            $"Native scene compositor update timed out; keeping current surface and waiting for completion: {timeoutException.Message}");

        if (!IsPresentGenerationCurrent(generation))
        {
            return;
        }

        _state.NeedsFrameRefresh = true;
        _state.DeferredPresentRetry = true;
        _state.ConsecutivePresentBusyCount++;
        int retryDelayMs = Math.Min(64, 8 << Math.Min(3, _state.ConsecutivePresentBusyCount - 1));
        _host.ScheduleDeferredPresentRetry(generation, retryDelayMs);

        if (inFlightCompositorTask != null && !inFlightCompositorTask.IsCompleted)
        {
            AsyncTaskObserver.Observe(inFlightCompositorTask, "DeferredCompositorCompletion");
            _ = inFlightCompositorTask.ContinueWith(
                _ =>
                {
                    if (_host.IsClosingOrClosed || _state.IsSuspendedForHiddenTab)
                    {
                        return;
                    }
                    try
                    {
                        _host.PostToUi(
                            () => WakeDeferredPresentRetryIfNeeded(generation),
                            Scene3DUiDispatchPriority.Render);
                    }
                    catch
                    {
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void MarkActivePresentFailedForSyncThrow(long presentToken, int generation, long renderSequence, string reason)
    {
        lock (_presentLock)
        {
            if (_activePresentToken == presentToken)
            {
                _activePresentOutcome = ActivePresentOutcome.Failed;
                _activePresentOutcomeReason = reason;
                _lastNonSuccessPresentToken = presentToken;
            }
        }

        if (renderSequence > 0L)
        {
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Faulted, reason, _timestampProvider());
        }
    }

    private void ObserveInFlightPresentTask(Task presentTask, long presentToken, int generation, string operationName) =>
        ObserveInFlightPresentTaskCore(presentTask, presentToken, generation, _state.LastAppliedRenderSequence, Volatile.Read(ref _cameraRevision), operationName);

    private void ObserveInFlightPresentTaskCore(
        Task presentTask,
        long presentToken,
        int generation,
        long renderSequence,
        long cameraRevision,
        string operationName)
    {
        AttachActivePresentTask(presentToken, presentTask);
        if (presentTask.IsCompleted)
        {
            CompleteInFlightPresent(
                presentToken,
                generation,
                renderSequence,
                cameraRevision,
                postWakeIfNeeded: false,
                taskFaulted: presentTask.IsFaulted,
                taskCanceled: presentTask.IsCanceled);
            AsyncTaskObserver.Observe(presentTask, operationName);
            return;
        }

        AsyncTaskObserver.Observe(presentTask, operationName);
        _ = presentTask.ContinueWith(
            completed => CompleteInFlightPresent(
                presentToken,
                generation,
                renderSequence,
                cameraRevision,
                postWakeIfNeeded: true,
                taskFaulted: completed.IsFaulted,
                taskCanceled: completed.IsCanceled),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CompleteInFlightPresent(
        long presentToken,
        int generation,
        long renderSequence,
        long cameraRevision,
        bool postWakeIfNeeded,
        bool taskFaulted,
        bool taskCanceled)
    {
        bool clearedOwnedToken = false;
        ActivePresentOutcome outcome = ActivePresentOutcome.Pending;
        string? outcomeReason = null;
        bool markedNonSuccess;
        lock (_presentLock)
        {
            markedNonSuccess = _lastNonSuccessPresentToken == presentToken;
            if (_activePresentToken == presentToken)
            {
                outcome = _activePresentOutcome;
                outcomeReason = _activePresentOutcomeReason;
                _activePresentToken = 0L;
                _activePresentGeneration = 0;
                _activePresentRenderSequence = 0L;
                _activePresentSequence = 0L;
                _activePresentCameraRevision = 0L;
                _activePresentWidth = 0;
                _activePresentHeight = 0;
                _activePresentStartedTimestamp = 0L;
                _activePresentTask = null;
                _activePresentOutcome = ActivePresentOutcome.Pending;
                _activePresentOutcomeReason = null;
                Volatile.Write(ref _state.ActivePresentToken, 0L);
                clearedOwnedToken = true;
            }
            else if (_activePresentToken == 0L
                && Interlocked.CompareExchange(ref _state.ActivePresentToken, 0L, presentToken) == presentToken)
            {
                _activePresentStartedTimestamp = 0L;
                clearedOwnedToken = true;
            }
        }

        long now = _timestampProvider();
        if (clearedOwnedToken)
        {
            FinalizeClearedPresent(
                generation,
                renderSequence,
                cameraRevision,
                outcome,
                outcomeReason,
                taskFaulted,
                taskCanceled,
                now);
        }

        if (!postWakeIfNeeded
            || !clearedOwnedToken
            || markedNonSuccess
            || outcome is ActivePresentOutcome.TimedOut or ActivePresentOutcome.Failed
            || taskFaulted
            || taskCanceled
            || _host.IsClosingOrClosed
            || _state.IsSuspendedForHiddenTab)
        {
            return;
        }

        _host.PostToUi(() =>
        {
            if (_state.IsSuspendedForHiddenTab
                || generation != _state.Generation
                || _host.IsClosingOrClosed
                || !_host.IsShaderViewEnabled)
            {
                return;
            }

            if (_state.HasDeferredRenderBehindPresent)
            {
                _state.HasDeferredRenderBehindPresent = false;
                _state.NeedsFrameRefresh = true;
            }

            if (_state.DeferredPresentRetry || _state.ConsecutiveSharedBusyCount > 0)
            {
                WakeDeferredPresentRetryIfNeeded(generation);
                return;
            }

            if (ShouldKeepFrameLoopAlive())
            {
                _host.EnsureFrameLoopRunning();
                Tick();
            }
        }, Scene3DUiDispatchPriority.Render);
    }

    private void FinalizeClearedPresent(
        int generation,
        long renderSequence,
        long cameraRevision,
        ActivePresentOutcome outcome,
        string? outcomeReason,
        bool taskFaulted,
        bool taskCanceled,
        long timestamp)
    {
        switch (outcome)
        {
            case ActivePresentOutcome.Confirmed:
                if (generation == _state.Generation)
                {
                    if (renderSequence > 0L)
                    {
                        _timeline.MarkPresentCompleted(generation, renderSequence, timestamp);
                    }
                    long previousRev = Volatile.Read(ref _lastPresentedCameraRevision);
                    if (cameraRevision > previousRev)
                    {
                        Volatile.Write(ref _lastPresentedCameraRevision, cameraRevision);
                    }
                    _stallMonitor.NotifyProgress(generation, cameraRevision, stillHasPendingPresent: HasActivePresent, timestamp);
                }
                break;

            case ActivePresentOutcome.TimedOut:
            case ActivePresentOutcome.Failed:
                break;

            default:
                if (renderSequence > 0L)
                {
                    if (taskFaulted)
                    {
                        _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Faulted, outcomeReason ?? "present-task-failed", timestamp);
                    }
                    else if (taskCanceled)
                    {
                        _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Canceled, outcomeReason ?? "present-task-canceled", timestamp);
                    }
                    else
                    {
                        _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Superseded, outcomeReason ?? "present-not-confirmed", timestamp);
                    }
                }
                break;
        }
    }

    private void PrepareNativeHostVisibility(int generation)
    {
        if (_retainedImageSnapshot != null) return;
        _host.NativeScenePresentationActive = true;
        _host.SetShaderFrame(null);
        if (_state.PresentedGeneration == generation)
        {
            if (!_host.IsGpuPreviewHostVisible)
            {
                _host.IsGpuPreviewHostVisible = true;
            }
            _host.SyncOverlayHostVisibility(allowOverlay: true, invalidate: false);
        }
    }

    private void RetriggerIfDirtyAndIdle(Scene3DShaderViewWorker worker)
    {
        if (worker != null
            && ReferenceEquals(worker, _state.Worker)
            && !worker.IsRenderBusy
            && !HasActivePresent
            && !_state.DeferredPresentRetry
            && (_state.NeedsFrameRefresh
                || (_host.IsViewportAvailable && _host.GetDirtyVersion() != _state.LastCapturedDirtyVersion)))
        {
            Tick();
        }
    }

    private static bool TryRequestVulkanReadbackRetry(Scene3DShaderViewSessionState state, int generation, Exception failure)
    {
        if (generation != state.Generation || state.WorkerBackendKind != ShaderPreviewBackendKind.Vulkan ||
            state.WorkerUsesVulkanZeroCopy ||
            failure is not Scene3DShaderViewWorker.ViewportTransferException { InnerException: TimeoutException } transfer)
            return false;
        // Only completion of a real readback can rearm recovery during a stall.
        // Unrelated graphics submissions must not keep a blocked viewport spinning.
        if (state.VulkanReadbackRecovery is { } recovery && recovery.Generation == generation &&
            transfer.CompletedVulkanReadbackBatch <= recovery.CompletedBatch)
            return false;
        state.VulkanReadbackRecovery = (generation, state.RenderSequence, transfer.CompletedVulkanReadbackBatch);
        state.NeedsFrameRefresh = true;
        state.DeferredPresentRetry = true;
        return true;
    }

    private void HandleRenderTaskFailure(Exception baseEx, int generation, long renderSequence = 0)
    {
        if (baseEx is OperationCanceledException)
        {
            if (renderSequence > 0)
                _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Canceled, "render-canceled", _timestampProvider());
            return;
        }
        if (TryRequestVulkanReadbackRetry(_state, generation, baseEx))
        {
            if (renderSequence > 0)
                _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.TimedOut, "vulkan-viewport-timeout", _timestampProvider());
            LogWarningOnce("vulkan-viewport-timeout", baseEx.Message, baseEx.Message);
            _host.ScheduleDeferredPresentRetry(generation);
            return;
        }
        if (_state.VulkanReadbackRecovery is { } recovery && recovery.Generation == generation &&
            _state.WorkerBackendKind == ShaderPreviewBackendKind.Vulkan && !_state.WorkerUsesVulkanZeroCopy &&
            baseEx is VulkanPresentBusyException or Scene3DShaderViewWorker.ViewportTransferException { InnerException: TimeoutException })
        {
            _state.DeferredPresentRetry = false;
            _host.CancelDeferredPresentRetry();
            // A stalled queue can keep all canceled slots busy. Never turn this
            // recovery attempt into an unbounded loop of presentation retries.
            if (baseEx is VulkanPresentBusyException)
                baseEx = new Scene3DShaderViewWorker.ViewportTransferException(Volatile.Read(ref _state.LastRenderedSignature),
                    new TimeoutException("Vulkan viewport readback remained busy after a timeout.", baseEx));
        }

        if (baseEx is OpenGlPreviewDevice.OpenGlPresentBusyException or VulkanPresentBusyException or D3D11SharedPresentBusyException)
            _presentationChange?.TransportBusy();
        if (baseEx is OpenGlPreviewDevice.OpenGlPresentBusyException or VulkanPresentBusyException)
        {
            if (renderSequence > 0)
                _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.BusySlot, baseEx.GetType().Name, _timestampProvider());
            _state.NeedsFrameRefresh = true;
            _state.DeferredPresentRetry = true;
            _state.ConsecutivePresentBusyCount++;
            int retryDelayMs = Math.Min(64, 4 << Math.Min(4, _state.ConsecutivePresentBusyCount - 1));
            _host.ScheduleDeferredPresentRetry(generation, retryDelayMs);
            return;
        }

        if (baseEx is D3D11SharedPresentBusyException)
        {
            if (renderSequence > 0)
                _timeline.MarkOutcome(
                    generation,
                    renderSequence,
                    SceneFrameOutcomeKind.BusySlot,
                    baseEx.Message,
                    _timestampProvider(),
                    _state.Worker?.CaptureD3D12BridgeSlotTelemetry());
            _state.NeedsFrameRefresh = true;
            _state.DeferredPresentRetry = true;
            _state.ConsecutiveSharedBusyCount++;
            int retryDelayMs = Math.Min(64, 4 << Math.Min(4, _state.ConsecutiveSharedBusyCount - 1));
            _host.ScheduleDeferredPresentRetry(generation, retryDelayMs);
            if (_state.ConsecutiveSharedBusyCount >= Scene3DShaderViewSessionState.MaxSilentSharedBusyFrames)
            {
                LogWarningOnce(
                    "render-shared-busy",
                    "keyed-mutex-stalled",
                    $"Scene shader view zero-copy shared present remained busy for {_state.ConsecutiveSharedBusyCount} consecutive frames.");
            }
            return;
        }

        if (renderSequence > 0)
            _timeline.MarkOutcome(generation, renderSequence, SceneFrameOutcomeKind.Faulted, baseEx.Message, _timestampProvider());
        _presentationChange?.Fail(baseEx);
        if (SceneRenderFailure.FindDeviceError(baseEx) is { } deviceError)
        {
            string reason = SceneRenderFailure.Describe(deviceError);
            LogWarningOnce("scene-device", reason, $"Scene rendering interrupted. {reason}");
            _state.DeviceFailed = true;
            StopCore(false, preservePlayback: true);
            _state.ShaderEnabledFlag = false;
            _host.SetShaderViewStatusText($"Rendering stopped. {reason}");
            return;
        }
        if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(baseEx))
        {
            HandleFatalDeviceFailure(generation, baseEx.Message);
        }
        else
        {
            if (baseEx is Scene3DShaderViewWorker.ViewportTransferException)
                _host.SetShaderViewStatusText(baseEx.Message);
            LogWarningOnce(
                "render-transient",
                baseEx.Message,
                $"Scene shader view frame skipped after transient error: {baseEx.Message}");
        }
    }

    internal static ShaderPreviewBackendKind? ResolvePreInitSurfaceBackend(
        ShaderPreviewBackendKind? preferredBackend,
        Func<ShaderPreviewBackendKind?, bool> canShareSurface,
        Func<string, string?>? readEnv = null)
    {
        if (preferredBackend is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan)
        {
            return canShareSurface(preferredBackend) ? preferredBackend.Value : null;
        }

        if (preferredBackend == ShaderPreviewBackendKind.Direct3D12 && OperatingSystem.IsWindows())
        {
            var reader = readEnv ?? Environment.GetEnvironmentVariable;
            D3D12PreviewDevice.PresentTransportMode presentMode;
            try
            {
                presentMode = D3D12OptimizationPolicy.ParsePresentMode(reader(D3D12OptimizationPolicy.EnvPresent));
            }
            catch (ArgumentException)
            {
                presentMode = D3D12PreviewDevice.PresentTransportMode.Auto;
            }

            if (presentMode != D3D12PreviewDevice.PresentTransportMode.Readback
                && canShareSurface(ShaderPreviewBackendKind.Direct3D11))
            {
                return ShaderPreviewBackendKind.Direct3D11;
            }
        }

        return null;
    }

    internal static bool IsPreInitSurfaceRequired(
        ShaderPreviewBackendKind? preferredBackend,
        Func<string, string?>? readEnv = null)
    {
        if (preferredBackend != ShaderPreviewBackendKind.Direct3D12)
        {
            return true;
        }

        var reader = readEnv ?? Environment.GetEnvironmentVariable;
        try
        {
            return D3D12OptimizationPolicy.ParsePresentMode(reader(D3D12OptimizationPolicy.EnvPresent))
                == D3D12PreviewDevice.PresentTransportMode.Dxgi;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private void ResetWorkerForNewSnapshot(Scene3DShaderViewRequest request)
    {
        var snapshot = request.Snapshot;
        _state.Generation++;
        int generation = _state.Generation;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        ClearActivePresentForTransition(generation, SceneFrameOutcomeKind.Canceled, "snapshot-worker-reset");
        _state.HasDeferredRenderBehindPresent = false;
        _state.HasUnconvergedTemporalState = false;
        _state.DeferredPresentRetry = false;
        _state.ConsecutivePresentBusyCount = 0;
        _host.CancelDeferredPresentRetry();
        var prepToken = _state.ResetPrepToken();
        if (!ReferenceEquals(snapshot, _retainedImageSnapshot))
        {
            _retainedImageSnapshot = null;
            _host.InvalidatePendingSurfacePresents();
            _host.SetShaderFrame(null);
        }

        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        var surfaceBackend = ResolvePreInitSurfaceBackend(preferredBackend, GraphicsRouting.Session.CanShareSurface);
        bool requireSurfaceReady = IsPreInitSurfaceRequired(preferredBackend);
        Task<bool>? surfaceInitTask = null;
        if (surfaceBackend.HasValue
            && !_host.IsGpuSurfaceReadyForBackend(surfaceBackend.Value)
            && _host.CanPreInitializeGpuSurface(surfaceBackend.Value))
        {
            surfaceInitTask = _host.TryPrepareGpuSurfaceAsync(surfaceBackend.Value);
        }

        bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
        var luidLookupBackend = surfaceBackend ?? preferredBackend;
        long? desiredPreferredLuid = luidLookupBackend.HasValue
            ? (_host.GetGpuSurfaceAdapterLuid(luidLookupBackend.Value) ?? (useVulkan ? null : _host.PreferredD3D11AdapterLuid))
            : (useVulkan ? null : _host.PreferredD3D11AdapterLuid);
        bool desiredEnableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
            && GraphicsRouting.Session.CanShareSurface(preferredBackend);
        var currentOpenGlViewport = _host.SharedOpenGlViewport;

        var oldSnapshot = _state.Snapshot;
        var oldWorker = _state.Worker;
        var oldSession = _state.AssetSession;
        _state.AssetSession = null;

        bool canRecycleWorker = surfaceInitTask == null
            && CanRecycleWorker(
                hasWorker: oldWorker != null,
                workerExited: oldWorker?.Completion.IsCompleted == true,
                deviceFailed: _state.DeviceFailed,
                workerBackendKind: _state.WorkerBackendKind,
                preferredBackend: preferredBackend,
                workerOpenGlViewportMatches: preferredBackend != ShaderPreviewBackendKind.OpenGL
                    ? oldWorker?.OpenGlViewport == null
                    : currentOpenGlViewport is not { IsActive: false } && ReferenceEquals(oldWorker?.OpenGlViewport, currentOpenGlViewport),
                workerUsesVulkanZeroCopy: _state.WorkerUsesVulkanZeroCopy,
                workerCreatedWithSharedPresent: _state.WorkerCreatedWithSharedPresent,
                desiredEnableSharedPresent: desiredEnableSharedPresent,
                workerAdapterLuid: _state.WorkerAdapterLuid,
                desiredAdapterLuid: desiredPreferredLuid);

        var (teardownTask, recycleResetState) = ScheduleTransitionTeardownOrRecycle(
            oldWorker, oldSession, canRecycleWorker);

        bool preserveStreamCache = ReferenceEquals(_state.StreamUsageMap?.Snapshot, snapshot);
        if (oldSnapshot != null && !ReferenceEquals(oldSnapshot, snapshot))
        {
            _sessionShaderCache?.ClearReaders();
        }
        _state.ClearSceneState(clearStreamCaches: !preserveStreamCache);
        _state.EnsureStreamCacheBoundToSnapshot(snapshot);

        if (teardownTask.IsCompleted
            && surfaceInitTask == null
            && recycleResetState == null)
        {
            _state.PendingTransitionSnapshot = null;
            _state.PendingTransitionGeneration = 0;
            CompleteWorkerInitializationForSnapshot(request, generation, prepToken);
            return;
        }

        _state.PendingTransitionSnapshot = snapshot;
        _state.PendingTransitionGeneration = generation;
        _host.SetShaderViewStatusText("Switching scene...");

        var transitionExecutionToken = CaptureExecutionToken();
        Task transition = CompleteSceneTransitionAsync(teardownTask, surfaceInitTask, requireSurfaceReady, snapshot, request,
            generation, prepToken, transitionExecutionToken, recycleResetState);
        if (_presentationChange is { } change)
        {
            _ = transition.ContinueWith(static (task, state) =>
                    ((ScenePresentationChange)state!).Fail(task.Exception!.GetBaseException()),
                change, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        AsyncTaskObserver.Observe(transition, "CompleteSceneTransition");
    }

    private (Task TeardownTask, Scene3DShaderRecycleResetState? RecycleState)
        ScheduleTransitionTeardownOrRecycle(
            Scene3DShaderViewWorker? oldWorker,
            Scene3DShaderAssetSession? oldSession,
            bool canRecycleWorker)
    {
        if (canRecycleWorker && oldWorker != null)
        {
            var recycleState = new Scene3DShaderRecycleResetState(oldWorker);
            var task = _state.TransitionGate.EnqueueTeardown(
                clearPending: oldWorker.ClearPendingWork,
                disposeResources: null,
                awaitCompletion: async () =>
                {
                    try
                    {
                        await oldWorker.ResetSceneAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        recycleState.Canceled = true;
                    }
                    catch (Exception ex)
                    {
                        recycleState.Fault = ex;
                    }

                    try { oldSession?.Dispose(); } catch { }
                },
                requestLohCompaction: false);
            return (task, recycleState);
        }

        _host.ClearVulkanZeroCopyCallbacks();
        _state.Worker = null;
        _state.WorkerCreatedWithSharedPresent = false;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerBackendKind = null;
        _state.WorkerAdapterLuid = null;

        Task surfaceReset = oldWorker != null ? _host.ResetGpuSurfaceImportsAsync() : Task.CompletedTask;
        var teardownTask = TeardownWorkerAndSession(oldWorker, oldSession, surfaceReset, shouldCompactLoh: false);
        return (teardownTask, null);
    }

    private async Task CompleteSceneTransitionAsync(
        Task teardownTask,
        Task<bool>? surfaceInitTask,
        bool requireSurfaceReady,
        Scene3DPreviewSnapshot snapshot,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken,
        Scene3DShaderRecycleResetState? recycleResetState = null)
    {
        if (!teardownTask.IsCompleted)
        {
            try { await teardownTask.ConfigureAwait(true); } catch { }
        }
        bool surfaceReady = true;
        if (surfaceInitTask != null)
        {
            try { surfaceReady = await surfaceInitTask.ConfigureAwait(true); }
            catch (Exception ex)
            {
                if (requireSurfaceReady && _presentationChange != null && generation == _state.Generation)
                    _presentationChange.Fail(ex);
                surfaceReady = false;
            }
        }

        if (_state.IsSuspendedForHiddenTab
            || generation != _state.Generation
            || prepToken.IsCancellationRequested
            || _host.IsClosingOrClosed
            || !_host.IsSceneModeActive
            || !_host.IsShaderViewEnabled
            || !IsExecutionTokenCurrent(executionToken))
        {
            return;
        }

        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        if (!surfaceReady && requireSurfaceReady && _presentationChange != null)
        {
            _presentationChange.Fail(new InvalidOperationException("The scene presentation surface could not be created."));
            return;
        }
        if (!ReferenceEquals(_host.CurrentSnapshot, snapshot))
        {
            return;
        }

        var (shouldAbort, recycledWorker) = await EvaluateRecycledWorkerStateAsync(recycleResetState, generation).ConfigureAwait(true);
        if (shouldAbort
            || _state.IsSuspendedForHiddenTab
            || generation != _state.Generation
            || prepToken.IsCancellationRequested
            || _host.IsClosingOrClosed
            || !IsExecutionTokenCurrent(executionToken)
            || !ReferenceEquals(_host.CurrentSnapshot, snapshot))
        {
            return;
        }

        var freshRequest = _host.CaptureViewRequest();
        CompleteWorkerInitializationForSnapshot(
            freshRequest != null && ReferenceEquals(freshRequest.Snapshot, snapshot) ? freshRequest : request,
            generation,
            prepToken,
            recycledWorker);
        Tick();
    }

    private async Task<(bool ShouldAbort, Scene3DShaderViewWorker? RecycledWorker)> EvaluateRecycledWorkerStateAsync(
        Scene3DShaderRecycleResetState? recycleResetState,
        int generation)
    {
        if (recycleResetState == null)
        {
            return (false, null);
        }

        if (recycleResetState.Fault != null)
        {
            if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(recycleResetState.Fault))
            {
                HandleFatalDeviceFailure(generation, recycleResetState.Fault.Message);
                return (true, null);
            }

            LogWarningOnce(
                "scene-recycle-reset",
                recycleResetState.Fault.Message,
                $"Scene shader view worker recycle reset failed, recreating worker: {recycleResetState.Fault.Message}");
            await RetireWorkerAfterRecycleFailureAsync(recycleResetState.Worker).ConfigureAwait(true);
            return (false, null);
        }

        if (!recycleResetState.Canceled
            && ReferenceEquals(_state.Worker, recycleResetState.Worker)
            && !recycleResetState.Worker.Completion.IsCompleted)
        {
            return (false, recycleResetState.Worker);
        }

        await RetireWorkerAfterRecycleFailureAsync(recycleResetState.Worker).ConfigureAwait(true);
        return (false, null);
    }

    private async Task RetireWorkerAfterRecycleFailureAsync(Scene3DShaderViewWorker worker)
    {
        if (!ReferenceEquals(_state.Worker, worker))
        {
            return;
        }

        _state.Worker = null;
        _state.WorkerCreatedWithSharedPresent = false;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerBackendKind = null;
        _state.WorkerAdapterLuid = null;
        await TeardownWorkerAndSession(worker, null, _host.ResetGpuSurfaceImportsAsync(), shouldCompactLoh: false)
            .ConfigureAwait(true);
    }

    private void CompleteWorkerInitializationForSnapshot(
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken,
        Scene3DShaderViewWorker? recycledWorker = null)
    {
        if (generation != _state.Generation || prepToken.IsCancellationRequested || _host.IsClosingOrClosed)
        {
            return;
        }

        var snapshot = request.Snapshot;
        if (!EnsureWorkerInstance(recycledWorker))
        {
            _presentationChange?.Fail(new InvalidOperationException("The OpenGL viewport is no longer active."));
            return;
        }

        _state.AssetSession = new Scene3DShaderAssetSession(
            _host.AssetsManager,
            _host.ResolveDiskPath,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            isProjectScanComplete: _host.IsProjectScanComplete)
        {
            ReferrerOriginalPath = _host.ActiveSceneSourcePath
        };
        _state.Snapshot = snapshot;
        _state.PreparationOrder = new(() => Scene3DShaderWavePlanner.BuildShaderCoherentPreparationOrder(snapshot));
        _state.HasMoreToPrepare = snapshot.Items.Count > 0;
        _state.NeedsFrameRefresh = true;

        var allReferencedLightmaps = SceneLightmapPlanner.CollectReferencedLightmapIndices(snapshot, includeInactive: true);
        _state.Lightmaps = snapshot.Lightmaps
            .Where(lm => lm != null && lm.Index >= 0 && lm.ColorLightmap.IsValid && allReferencedLightmaps.Contains(lm.Index))
            .ToFrozenDictionary(lm => lm.Index);

        var initialFastBatch = _state.SnapshotPendingFastMeshes(snapshot);
        if (initialFastBatch.Count > 0)
        {
            _uploads.DispatchFastFallbackMeshUploads(_state.Worker!, initialFastBatch, generation, prepToken);
        }

        _environmentLoadToken = CaptureExecutionToken();
        _state.EnvironmentLoading = true;
        _environment.StartEnvironmentLoadAsync(_state.Worker!, _state.AssetSession, request, generation, prepToken, _state.Variants);
    }

    private bool EnsureWorkerInstance(Scene3DShaderViewWorker? recycledWorker)
    {
        if (recycledWorker != null
            && ReferenceEquals(_state.Worker, recycledWorker)
            && !recycledWorker.Completion.IsCompleted)
        {
            return true;
        }

        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        var surfaceBackend = ResolvePreInitSurfaceBackend(preferredBackend, GraphicsRouting.Session.CanShareSurface);
        bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
        var luidLookupBackend = surfaceBackend ?? preferredBackend;
        long? preferredLuid = luidLookupBackend.HasValue
            ? (_host.GetGpuSurfaceAdapterLuid(luidLookupBackend.Value) ?? (useVulkan ? null : _host.PreferredD3D11AdapterLuid))
            : (useVulkan ? null : _host.PreferredD3D11AdapterLuid);
        bool enableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
            && GraphicsRouting.Session.CanShareSurface(preferredBackend);

        if (useVulkan)
        {
            bool shared = GraphicsRouting.Session.CanShareSurface(preferredBackend);
            var options = new VulkanContextOptions(PreferredAdapterLuid: preferredLuid);
            _state.Worker = shared
                ? Scene3DShaderViewWorker.CreateForVulkan(options, enableZeroCopyPresent: true)
                : Scene3DShaderViewWorker.CreateForVulkanViewport(options);
            _state.WorkerBackendKind = ShaderPreviewBackendKind.Vulkan;
            _state.WorkerCreatedWithSharedPresent = false;
            _state.WorkerAdapterLuid = preferredLuid;
            _state.WorkerUsesVulkanZeroCopy = shared;
            return true;
        }

        if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
        {
            var viewport = _host.SharedOpenGlViewport;
            if (!_host.IsViewportAvailable || viewport is { IsActive: false }) return false;
            _state.Worker = new Scene3DShaderViewWorker(viewport);
            _state.WorkerBackendKind = ShaderPreviewBackendKind.OpenGL;
            _state.WorkerCreatedWithSharedPresent = false;
            _state.WorkerUsesVulkanZeroCopy = false;
            _state.WorkerAdapterLuid = null;
            return true;
        }

        if (preferredBackend is not (ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12))
            throw new PlatformNotSupportedException(GraphicsRouting.Current.Error ?? "No supported scene renderer is available.");
        _state.WorkerBackendKind = preferredBackend;
        _state.WorkerCreatedWithSharedPresent = enableSharedPresent;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerAdapterLuid = preferredLuid;
        _state.Worker = new Scene3DShaderViewWorker(() => CreateSceneRenderer(preferredLuid, enableSharedPresent));
        return true;
    }

    private static ShaderPreviewRenderer.SceneRenderer CreateSceneRenderer(
        long? preferredAdapterLuid,
        bool enableSharedPresent)
    {
        try
        {
            return new ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid, enableSharedPresent, singleThreaded: true);
        }
        catch (Exception ex)
        {
            throw new Scene3DShaderDeviceInitializationException(ex.Message, ex);
        }
    }

    private bool HasUnpreparedActivatedItem(Scene3DShaderViewRequest request)
    {
        if (request.ActivatedItems is not { Count: > 0 } items) return false;
        int uniqueMeshCount = request.Snapshot.UniqueMeshes.Count;
        bool meshStreamingActive = _host.IsMeshStreamingActive;
        var (variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind) =
            SceneMaterialVariants.ResolveVariantKeyOptions(
                request.Snapshot,
                backendKind: _state.WorkerBackendKind);
        var pipelineOptions = SceneMaterialVariants.ResolveEffectivePipelineOptions(
            request.Snapshot,
            ResolveActiveCamera(request));
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.IsCollider) continue;

            bool hasKey = _state.Variants.TryGetRealMaterialKey(
                item, _state.Lightmaps, request.Uses2DRenderer,
                variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind,
                pipelineOptions,
                out int matKey, out _, out _, out _);
            if (hasKey && !_state.MaterialStates.ContainsKey(matKey))
            {
                return true;
            }

            if ((uint)item.MeshIndex < (uint)uniqueMeshCount)
            {
                var tier = _state.MeshTiers.GetValueOrDefault(item.MeshIndex, Scene3DShaderMeshTier.None);
                bool needsFull = hasKey
                    && _state.MaterialStates.TryGetValue(matKey, out var st)
                    && st == Scene3DShaderAssetState.Ready
                    && _state.MaterialsRequiringFullMesh.Contains(matKey);
                if (Scene3DShaderWavePlanner.ShouldUpgradeMeshInPrepWave(tier, needsFull, meshStreamingActive))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void TryStartNextPrepWave(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        bool showInactiveObjects,
        int generation,
        CancellationToken prepToken)
    {
        string effectiveSignature = ResolveEffectivePipelineSignature(request.Snapshot, request);
        ApplyEffectivePipelineSignatureIfChanged(effectiveSignature, request.Uses2DRenderer);
        if (_state.PrepShowInactive != showInactiveObjects)
        {
            bool enabledInactive = showInactiveObjects && _state.PrepShowInactive != true;
            _state.PrepShowInactive = showInactiveObjects;
            if (enabledInactive)
            {
                _state.NextPrepItem = 0;
            }
        }
        _state.HasMoreToPrepare = false;
        if (_state.PreparationOrder == null || request.Snapshot.Items.Count == 0)
        {
            return;
        }

        var waveInput = CaptureSceneShaderWaveInput(request, showInactiveObjects);
        var executionToken = CaptureExecutionToken();
        _state.Preparing = true;
        UpdateStatus(_state.LastRenderedCount, force: false);
        AsyncTaskObserver.Observe(
            RunPrepWaveAsync(worker, session, waveInput, effectiveSignature, generation, prepToken, executionToken),
            "RunPrepWave");
    }

    private SceneShaderWaveInput CaptureSceneShaderWaveInput(Scene3DShaderViewRequest request, bool showInactiveObjects)
    {
        var knownMaterialKeys = new HashSet<int>(_state.MaterialStates.Keys);
        var readyMaterialKeys = new HashSet<int>();
        foreach (var kvp in _state.MaterialStates)
        {
            if (kvp.Value == Scene3DShaderAssetState.Ready)
            {
                readyMaterialKeys.Add(kvp.Key);
            }
        }

        int effectiveFogMode = SceneMaterialVariants.ResolveEffectiveFogMode(request.Snapshot);
        var activeCamera = ResolveActiveCamera(request);
        var pipelineOptions = SceneMaterialVariants.ResolveEffectivePipelineOptions(request.Snapshot, activeCamera);

        return new SceneShaderWaveInput(
            Snapshot: request.Snapshot,
            PreparationOrder: _state.PreparationOrder!,
            ActivatedItems: request.ActivatedItems,
            ExistingMaterialMeshIndex: _state.MaterialMeshIndex,
            StartIndex: _state.NextPrepItem,
            ShowInactiveObjects: showInactiveObjects,
            KnownMaterialKeys: knownMaterialKeys,
            ReadyMaterialKeys: readyMaterialKeys,
            MaterialsRequiringFullMesh: new HashSet<int>(_state.MaterialsRequiringFullMesh),
            MeshTiersSnapshot: new Dictionary<int, Scene3DShaderMeshTier>(_state.MeshTiers),
            UrgentFullMeshUpgrades: _state.UrgentFullMeshUpgrades.ToImmutable(),
            DeclaredLightmaps: _state.Lightmaps,
            Uses2DRenderer: request.Uses2DRenderer,
            EffectiveFogMode: effectiveFogMode,
            RetainCpuOccluders: _host.ShouldRetainCpuOccluderMeshes(),
            Generation: _state.Generation,
            MeshStreamingActive: _host.IsMeshStreamingActive,
            AssetStreamingActive: _host.IsAssetStreamingActive,
            Variants: _state.Variants,
            ActiveCamera: activeCamera,
            PipelineOptions: pipelineOptions);
    }

    private async Task RunPrepWaveAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        SceneShaderWaveInput input,
        string effectivePipelineSignature,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken)
    {
        var acc = new SceneShaderWaveResults(input.ExistingMaterialMeshIndex, input.StartIndex);

        await Scene3DShaderWavePlanner.RunPrepWaveWithGuaranteedCompletionAsync(
            waveWork: () => _waves.ExecuteAsync(worker, session, input, acc, prepToken),
            postCompletion: (wasCanceled, unhandledError) =>
            {
                if (unhandledError != null)
                {
                    if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(unhandledError))
                    {
                        Volatile.Write(ref acc.FatalDeviceError, unhandledError.Message);
                    }
                    else
                    {
                        LogWarningOnce(
                            "prep-wave",
                            unhandledError.Message,
                            $"Real shader wave preparation encountered an error: {unhandledError.Message}");
                    }
                }

                CommitPrepWaveResultsOnUi(input, acc, effectivePipelineSignature, generation, prepToken, executionToken, wasCanceled);
            }).ConfigureAwait(false);
    }

    private void CommitPrepWaveResultsOnUi(
        SceneShaderWaveInput input,
        SceneShaderWaveResults acc,
        string effectivePipelineSignature,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken,
        bool wasCanceled)
    {
        string? capturedFatal = Volatile.Read(ref acc.FatalDeviceError);
        bool capturedHasMore = Volatile.Read(ref acc.HasMoreAfterWave) != 0;
        var capturedMaterialOutcomes = acc.MaterialOutcomes.ToArray();
        var capturedMeshOutcomes = acc.MeshOutcomes.ToArray();
        var capturedOccluders = acc.Occluders.ToArray();
        var capturedUnavailable = acc.UnavailableMeshes.ToArray();
        var capturedConsumedUrgent = acc.ConsumedUrgentUpgrades;
        var capturedMatMeshIndex = acc.BuiltMaterialMeshIndex;
        int capturedNextIndex = acc.NextIndex;

        _host.PostToUi(() =>
        {
            if (!_state.AcceptsWave(generation, input.Snapshot, prepToken)
                || _host.IsClosingOrClosed
                || !IsExecutionTokenCurrent(executionToken))
            {
                return;
            }

            _state.Preparing = false;
            bool pipelineMatches = ReferenceEquals(_state.Variants, input.Variants)
                && string.Equals(_state.PrepEffectivePipelineSignature, effectivePipelineSignature, StringComparison.Ordinal)
                && _state.PrepUses2DRenderer == input.Uses2DRenderer;
            if (wasCanceled || !pipelineMatches)
            {
                if (!prepToken.IsCancellationRequested
                    && (!pipelineMatches || _state.HasMoreToPrepare || _state.UrgentFullMeshUpgrades.Count > 0))
                {
                    if (!pipelineMatches)
                    {
                        _state.HasMoreToPrepare = true;
                    }
                    Tick();
                }
                return;
            }

            if (capturedMatMeshIndex != null
                && ReferenceEquals(_state.Lightmaps, input.DeclaredLightmaps)
                && ReferenceEquals(_state.Variants, input.Variants))
            {
                _state.MaterialMeshIndex = capturedMatMeshIndex;
            }

            if (capturedFatal != null)
            {
                HandleFatalDeviceFailure(generation, capturedFatal);
                return;
            }

            ApplyWaveMeshAndMaterialResults(
                input.Snapshot, capturedOccluders, capturedMeshOutcomes, capturedUnavailable,
                capturedConsumedUrgent, capturedMaterialOutcomes, capturedMatMeshIndex, ref capturedHasMore);

            if (!_state.HasMoreToPrepare)
            {
                _state.NextPrepItem = capturedNextIndex;
            }
            _state.HasMoreToPrepare |= capturedHasMore || _state.UrgentFullMeshUpgrades.Count > 0;
            UpdateStatus(_state.LastRenderedCount, force: true);

            if (_state.AssetsChanged || _state.HasMoreToPrepare)
            {
                Tick();
            }

            TryReleaseIdleSessionHeaders(generation);
        }, Scene3DUiDispatchPriority.Normal);
    }

    private void ApplyWaveMeshAndMaterialResults(
        Scene3DPreviewSnapshot snapshot,
        (int MeshIndex, Scene3DOccluderMesh Occluder)[] capturedOccluders,
        (int MeshIndex, Scene3DShaderMeshTier Tier)[] capturedMeshOutcomes,
        int[] capturedUnavailable,
        List<int>? capturedConsumedUrgent,
        Scene3DShaderMaterialPrepOutcome[] capturedMaterialOutcomes,
        Scene3DShaderMaterialMeshIndex? capturedMatMeshIndex,
        ref bool capturedHasMore)
    {
        if (capturedOccluders.Length > 0)
        {
            _state.PendingOccluderDirtyFromWave = true;
            _host.SetSceneShaderOccluders(snapshot, capturedOccluders);
        }

        if (capturedMeshOutcomes.Length > 0)
        {
            for (int i = 0; i < capturedMeshOutcomes.Length; i++)
            {
                var (meshIndex, tier) = capturedMeshOutcomes[i];
                _state.MeshTiers[meshIndex] = tier;
            }
            _state.DrawStateDirty = true;
            _state.AssetsChanged = true;
        }

        if (capturedUnavailable.Length > 0)
        {
            for (int i = 0; i < capturedUnavailable.Length; i++)
            {
                int meshIndex = capturedUnavailable[i];
                _state.MeshTiers[meshIndex] = _state.MeshTiers.GetValueOrDefault(meshIndex) == Scene3DShaderMeshTier.FastUploaded
                    ? Scene3DShaderMeshTier.CompactOnly
                    : Scene3DShaderMeshTier.Unsupported;
            }
            _state.DrawStateDirty = true;
            _state.AssetsChanged = true;
        }

        if (capturedConsumedUrgent != null)
        {
            for (int i = 0; i < capturedConsumedUrgent.Count; i++)
            {
                _state.UrgentFullMeshUpgrades.Remove(capturedConsumedUrgent[i]);
            }
        }

        List<int>? newlyRequiringFullMesh = capturedMaterialOutcomes.Length > 0 ? new List<int>() : null;
        ApplyMaterialOutcomesOnUi(capturedMaterialOutcomes, newlyRequiringFullMesh);

        if (newlyRequiringFullMesh is { Count: > 0 })
        {
            int queued = Scene3DShaderWavePlanner.QueueUrgentFullMeshUpgradesForMaterials(
                newlyRequiringFullMesh,
                _state.MaterialMeshIndex ?? capturedMatMeshIndex,
                _state.MeshTiers,
                _state.UrgentFullMeshUpgrades,
                includeInactive: _host.ShowInactiveObjects);
            if (queued > 0)
            {
                capturedHasMore = true;
            }
        }
    }

    private void ApplyMaterialOutcomesOnUi(
        IReadOnlyList<Scene3DShaderMaterialPrepOutcome> outcomes,
        List<int>? newlyRequiringFullMesh)
    {
        if (outcomes.Count == 0) return;

        bool needsRedraw = false;
        bool stateChanged = false;
        for (int i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            if (outcome.MaterialKey == 0) continue;

            _state.MaterialStates[outcome.MaterialKey] = outcome.State;
            stateChanged = true;
            if (outcome.State == Scene3DShaderAssetState.Ready)
            {
                needsRedraw = true;
                if (outcome.IsAnimated) _state.AnimatedMaterials.Add(outcome.MaterialKey);
                else _state.AnimatedMaterials.Remove(outcome.MaterialKey);

                if (outcome.RequiresFullMeshAttributes)
                {
                    _state.MaterialsRequiringFullMesh.Add(outcome.MaterialKey);
                    newlyRequiringFullMesh?.Add(outcome.MaterialKey);
                }
                else
                {
                    _state.MaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
                }
            }
            else
            {
                needsRedraw |= outcome.State == Scene3DShaderAssetState.InvalidTexture;
                _state.AnimatedMaterials.Remove(outcome.MaterialKey);
                _state.MaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
            }
        }

        if (stateChanged) _state.DrawStateDirty = true;
        if (needsRedraw) _state.AssetsChanged = true;
    }

    private bool CanRenderUnifiedContent() =>
        _state.HasRenderedUnifiedFrame
        || _state.HasSkybox
        || GetOrBuildDrawStateSnapshot().HasAnyRenderablePair;

    private Scene3DShaderDrawStateSnapshot GetOrBuildDrawStateSnapshot()
    {
        if (!_state.DrawStateDirty)
        {
            return _state.DrawStateSnapshot;
        }

        var readyMeshes = new HashSet<int>();
        var fastUploadedMeshes = new HashSet<int>();
        foreach (var kvp in _state.MeshTiers)
        {
            if (kvp.Value is Scene3DShaderMeshTier.FastUploaded or Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly)
            {
                readyMeshes.Add(kvp.Key);
            }
            if (kvp.Value == Scene3DShaderMeshTier.FastUploaded)
            {
                fastUploadedMeshes.Add(kvp.Key);
            }
        }

        _state.DrawStateSnapshot = new Scene3DShaderDrawStateSnapshot(
            new Dictionary<int, Scene3DShaderAssetState>(_state.MaterialStates),
            new HashSet<int>(_state.AnimatedMaterials),
            fastUploadedMeshes,
            new HashSet<int>(_state.MaterialsRequiringFullMesh),
            new HashSet<int>(_state.ReadyLiveOverrideMaterials),
            readyMeshes,
            new HashSet<int>(_state.UploadedSessionMeshKeys),
            new HashSet<int>(_state.UploadedAnimatedMeshKeys),
            new HashSet<int>(_state.LoadedLightmapIndices),
            new HashSet<int>(_state.FailedLightmapIndices),
            _state.EnvironmentLoadCompleted,
            _state.Lightmaps,
            _state.ReflectionProbeBounds,
            _state.Variants);
        _state.DrawStateDirty = false;
        return _state.DrawStateSnapshot;
    }

    private void TryReleaseIdleSessionHeaders(int generation)
    {
        if (generation != _state.Generation
            || _host.IsClosingOrClosed
            || _state.Preparing
            || _state.HasMoreToPrepare
            || _state.UrgentFullMeshUpgrades.Count > 0
            || !_state.EnvironmentLoadCompleted
            || _state.DeferredLightmapLoading
            || _host.IsMeshStreamingActive)
        {
            return;
        }

        var session = _state.AssetSession;
        var sessionShaderCache = _sessionShaderCache;
        bool hasStandaloneToRelease = session != null && session.OpenStandaloneFileCount > 0;
        bool hasReadersToRelease = sessionShaderCache != null && sessionShaderCache.ReaderCount > 0;
        bool needsOneTimeIdleCompact = _state.IdleCompactedGeneration != generation;
        if (!hasStandaloneToRelease && !hasReadersToRelease && !needsOneTimeIdleCompact)
        {
            return;
        }

        _state.IdleCompactedGeneration = generation;
        if (hasReadersToRelease)
        {
            _ = sessionShaderCache!.ClearReaders(clearSharedSegmentCache: false);
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (session != null)
                {
                    _ = session.ReleaseIdleStandaloneFileHeaders();
                }

                BigArrayPool<byte>.TrimLargeBuffers();
                BigArrayPool<System.Numerics.Vector4>.TrimLargeBuffers();
                BigArrayPool<float>.TrimLargeBuffers();
                BigArrayPool<uint>.TrimLargeBuffers();
            }
            catch
            {
            }
        });
    }

    public void LogWarningOnce(string key, string reason, string message)
    {
        if (!_state.LoggedWarnings.TryAdd((key ?? string.Empty, reason ?? string.Empty), 0))
        {
            return;
        }

        Logger.Warning(message);
    }

    private void HandleFatalDeviceFailure(int generation, string reason)
    {
        if (generation != _state.Generation || _host.IsClosingOrClosed)
        {
            return;
        }

        LogWarningOnce("scene-device", reason, $"Scene shader device unavailable: {reason}");
        _presentationChange?.Fail(new InvalidOperationException(reason));
        _state.DeviceFailed = true;
        StopCore(false, preservePlayback: _presentationChange != null);
        _state.ShaderEnabledFlag = false;
        _host.SetShaderViewStatusText($"Real shaders unavailable. {reason}");
    }

    private void UpdateStatus(int renderedCount, bool force)
    {
        if (!_host.IsShaderViewEnabled) return;

        _state.LastRenderedCount = renderedCount;
        long now = _timestampProvider();
        if (!force && _state.LastStatusUpdateTimestamp != 0
            && ElapsedMillisecondsSince(_state.LastStatusUpdateTimestamp, now) < Scene3DShaderViewSessionState.StatusThrottleMs)
        {
            return;
        }

        _state.LastStatusUpdateTimestamp = now;
        int ready = 0;
        int pending = 0;
        int unavailable = 0;
        foreach (var state in _state.MaterialStates.Values)
        {
            switch (state)
            {
                case Scene3DShaderAssetState.Ready: ready++; break;
                case Scene3DShaderAssetState.InvalidTexture:
                case Scene3DShaderAssetState.Unsupported: unavailable++; break;
                case Scene3DShaderAssetState.Pending: pending++; break;
            }
        }

        bool hasFrameCounts = _state.HasRenderedUnifiedFrame
            || _state.LastRealDrawCount > 0
            || _state.LastFallbackDrawCount > 0;
        int realDrawCount = hasFrameCounts ? _state.LastRealDrawCount : ready;
        int fallbackCount = hasFrameCounts ? _state.LastFallbackDrawCount : 0;
        bool loadingMore = pending > 0 || _state.Preparing || _state.HasMoreToPrepare;
        bool shadowsActive = _host.EnableShadows
            && Scene3DEnvironmentCoordinator.AreShadowsSupportedForEnvironment(_state.Snapshot?.Environment);
        _host.SetShaderViewStatusText(Scene3DEnvironmentCoordinator.FormatStatusText(
            realDrawCount,
            fallbackCount,
            loadingMore,
            shadowsActive,
            _state.HasSkybox,
            _host.EnableSkybox,
            realReadyUniqueMaterialCount: ready,
            unavailableMaterialCount: unavailable));
    }

    private double ElapsedMillisecondsSince(long startTimestamp, long nowTimestamp = 0)
    {
        if (startTimestamp <= 0)
        {
            return double.PositiveInfinity;
        }

        long now = nowTimestamp > 0 ? nowTimestamp : _timestampProvider();
        long elapsed = now - startTimestamp;
        return elapsed <= 0 ? 0.0 : elapsed * 1000.0 / _timestampFrequency;
    }

    public void Dispose()
    {
        _presentationChange?.Cancel();
        _stallMonitor.Dispose();
        _state.Dispose();
    }
}
