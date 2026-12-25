#nullable enable
using System;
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
using Vector3 = System.Numerics.Vector3;

internal sealed class SceneRenderingCoordinator : IDisposable
{
    private const double MinPressureEvictionCooldownMs = 2000.0;
    private const double ActivePresentWatchdogTimeoutMs = 2000.0;
    private const int ActivePresentCheckIntervalMs = 16;

    private readonly Scene3DShaderViewSessionState _state;
    private readonly ISceneRenderingHost _host;
    private readonly Scene3DEnvironmentCoordinator _environment;
    private readonly SceneShaderWaveExecution _waves;
    private readonly SceneDynamicMeshUploader _dynamicMeshes;
    private readonly SceneIncrementalUploads _uploads;
    private readonly SceneFrameBuilder _frames;
    private ShaderPreviewSceneCache? _sessionShaderCache;
    private Func<ExecutionContextToken>? _executionTokenProvider;
    private ExecutionContextToken _environmentLoadToken = ExecutionContextToken.Empty;
    private WalkCollisionEnvelope _walkEnvelope;
    private IReadOnlySet<int>? _selectedItemIndices;
    private Vector3 _lastStreamingCameraPos;
    private Vector3 _lastStreamingVelocity;
    private long _lastStreamingCameraTimestamp;
    private bool _hasLastStreamingCameraPos;
    private long _lastPressureEvictionTimestamp;
    private int _evictionKeepSetsInFlight;
    private long _activePresentStartedTimestamp;

    public void UpdateWalkCollisionEnvelope(WalkCollisionEnvelope envelope)
    {
        _walkEnvelope = envelope;
        var snapshot = _state.Snapshot;
        if (snapshot == null)
        {
            return;
        }

        var current = _state.StreamingPriority.CurrentState;
        if (_state.StreamingPriority.HasCameraState)
        {
            _state.StreamingPriority.UpdateCameraState(current with { WalkEnvelope = envelope });
        }
    }

    public void UpdateSelectedItems(IReadOnlySet<int>? selectedItemIndices)
    {
        _selectedItemIndices = selectedItemIndices;
        if (_state.StreamingPriority.HasCameraState)
        {
            var current = _state.StreamingPriority.CurrentState;
            _state.StreamingPriority.UpdateCameraState(current with { SelectedItemIndices = selectedItemIndices });
        }
    }

    public void TriggerDistantResourceEviction(long targetBytesToFree = 0, bool forceMemoryPressure = false)
    {
        var worker = _state.Worker;
        var snapshot = _state.Snapshot;
        if (worker == null || snapshot == null || !_state.HasRenderedUnifiedFrame)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _evictionKeepSetsInFlight, 1, 0) != 0)
        {
            return;
        }

        bool started = false;
        try
        {
            if (!_state.StreamingPriority.ShouldEvaluateDistantEviction(forceMemoryPressure))
            {
                return;
            }

            if (forceMemoryPressure)
            {
                Volatile.Write(ref _lastPressureEvictionTimestamp, Stopwatch.GetTimestamp());
            }

            int generation = _state.Generation;
            var priority = _state.StreamingPriority;
            var resolveDiskPath = _host.ResolveDiskPath;
            int[]? sessionKeys = _state.UploadedSessionMeshKeys.Count > 0 ? _state.UploadedSessionMeshKeys.ToArray() : null;
            int[]? animKeys = _state.UploadedAnimatedMeshKeys.Count > 0 ? _state.UploadedAnimatedMeshKeys.ToArray() : null;

            started = true;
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

                    var keepSets = priority.ComputeKeepSets(snapshot, resolveDiskPath);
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
                    Interlocked.Exchange(ref _evictionKeepSetsInFlight, 0);
                }
            });
        }
        finally
        {
            if (!started)
            {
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
                _state.StreamingPriority.NotifyResourcesEvicted();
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
                _state.StreamingPriority.NotifyResourcesEvicted();
                _host.EnsureFrameLoopRunning();
            }
        }, Scene3DUiDispatchPriority.Normal);
    }

    private static bool IsSystemMemoryUnderPressure(out long targetBytesToFree)
    {
        try
        {
            var memInfo = GC.GetGCMemoryInfo();
            if (memInfo.HighMemoryLoadThresholdBytes > 0 && memInfo.MemoryLoadBytes >= memInfo.HighMemoryLoadThresholdBytes)
            {
                long over = Math.Max(0L, memInfo.MemoryLoadBytes - memInfo.HighMemoryLoadThresholdBytes);
                targetBytesToFree = Math.Max(64L * 1024 * 1024, over + 64L * 1024 * 1024);
                return true;
            }
        }
        catch
        {
        }

        targetBytesToFree = 0L;
        return false;
    }

    private bool TryRecoverStalledActivePresent()
    {
        long activeToken = Volatile.Read(ref _state.ActivePresentToken);
        if (activeToken == 0L)
        {
            return false;
        }

        long startedTs = Volatile.Read(ref _activePresentStartedTimestamp);
        if (startedTs <= 0L)
        {
            Volatile.Write(ref _activePresentStartedTimestamp, Stopwatch.GetTimestamp());
            return false;
        }

        if (ElapsedMillisecondsSince(startedTs) < ActivePresentWatchdogTimeoutMs)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _state.ActivePresentToken, 0L, activeToken) == activeToken)
        {
            Volatile.Write(ref _activePresentStartedTimestamp, 0L);
            _state.HasDeferredRenderBehindPresent = false;
            _state.NeedsFrameRefresh = true;
            LogWarningOnce(
                "active-present-watchdog",
                "present-watchdog-timeout",
                $"Scene shader view compositor present timed out after {ActivePresentWatchdogTimeoutMs:F0} ms; clearing stale present token to resume rendering.");
            return true;
        }

        return false;
    }

    private static bool IsFiniteVector(in Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public SceneRenderingCoordinator(Scene3DShaderViewSessionState state, ISceneRenderingHost host)
        : this(state, host, shaderSceneCache: null, executionTokenProvider: null)
    {
    }

    public SceneRenderingCoordinator(
        Scene3DShaderViewSessionState state,
        ISceneRenderingHost host,
        ShaderPreviewSceneCache? shaderSceneCache,
        Func<ExecutionContextToken>? executionTokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        _state = state;
        _host = host;
        _sessionShaderCache = shaderSceneCache;
        _executionTokenProvider = executionTokenProvider;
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
        _state.IsSuspendedForHiddenTab = true;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        Volatile.Write(ref _state.ActivePresentToken, 0L);
        Volatile.Write(ref _activePresentStartedTimestamp, 0L);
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
        _host.EnsureFrameLoopRunning();
        Tick();
    }

    public void PauseForSceneTransition()
    {
        _state.DeferShaderViewStartDuringSceneLoad = true;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        Volatile.Write(ref _state.ActivePresentToken, 0L);
        Volatile.Write(ref _activePresentStartedTimestamp, 0L);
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
        if (_state.Worker == null || _state.Snapshot == null || _state.PrepCts != null)
        {
            return;
        }

        var prepToken = _state.ReplacePrepCts(new CancellationTokenSource())!.Token;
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

    public void Start()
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
        _state.Clock.Restart();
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

    public void Stop(bool synchronousDispose = false)
    {
        _state.IsSuspendedForHiddenTab = false;
        _state.EnvironmentLoading = false;
        _environmentLoadToken = ExecutionContextToken.Empty;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        _state.ShaderEnabledFlag = _host.IsShaderViewEnabled;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        Volatile.Write(ref _state.ActivePresentToken, 0L);
        Volatile.Write(ref _activePresentStartedTimestamp, 0L);
        _state.HasDeferredRenderBehindPresent = false;
        _state.HasUnconvergedTemporalState = false;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.DeferredPresentRetry = false;
        _state.ConsecutivePresentBusyCount = 0;
        _host.CancelDeferredPresentRetry();
        _host.StopFrameLoop();
        _host.InvalidatePendingSurfacePresents();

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

        _host.SetShaderFrame(null);
        _host.NativeScenePresentationActive = false;
        _host.IsGpuPreviewHostVisible = false;
        _host.SetOverlayHostVisible(false);
        Task surfaceReset = synchronousDispose ? _host.ResetGpuSurfaceAsync() : _host.ResetGpuSurfaceImportsAsync();
        _host.ClearVulkanZeroCopyCallbacks();
        _host.SetGpuHiZActive(false);
        if (_host.IsSceneModeActive && !_host.IsShaderViewEnabled)
        {
            _host.RequestDeferredGlFallbackSyncIfNeeded();
        }

        _ = TeardownWorkerAndSession(worker, session, surfaceReset, shouldCompactLoh && !synchronousDispose);
        _state.ClearSceneState(clearStreamCaches: !_host.IsSceneModeActive);
        _state.Clock.Reset();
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

        if (Volatile.Read(ref _state.ActivePresentToken) != 0L)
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
            return 0;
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

            var prepToken = (_state.PrepCts ?? _state.ReplacePrepCts(new CancellationTokenSource()))!.Token;
            _uploads.DispatchFastFallbackMeshUploads(
                _state.Worker,
                toUpload,
                _state.Generation,
                prepToken);
        }, Scene3DUiDispatchPriority.Render);
    }

    public TerrainData? ResolveTerrainDataEphemeral(string sourceFileName, long pathId)
    {
        if (string.IsNullOrEmpty(sourceFileName) || pathId == 0)
        {
            return null;
        }

        var files = _host.AssetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, sourceFileName, StringComparison.OrdinalIgnoreCase))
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

        var files = _host.AssetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, unique.MeshSourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(unique.MeshPathId, out var obj) && obj is Mesh m)
            {
                return m;
            }
        }
        return null;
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
            return;
        }

        TryRecoverStalledActivePresent();

        var activeDisplayMode = _host.GetActiveDisplayMode();
        if (HandleDisplayModeGate(activeDisplayMode))
        {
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
            return;
        }

        if (!EnsureWorkerReadyForRequest(request, out var worker, out var session, out bool isNewSnapshot))
        {
            return;
        }

        bool dirtyChanged = isNewSnapshot || dirtyVersion != _state.LastCapturedDirtyVersion;
        bool isImmediateInput = RecordCapturedFrameState(request, dirtyVersion, isNewSnapshot, dirtyChanged, worker);
        var prepToken = (_state.PrepCts ?? _state.ReplacePrepCts(new CancellationTokenSource()))!.Token;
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
            double nowMs = Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);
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
        if (existingWorker == null && isOpenGlPrimary && _host.SharedOpenGlViewport == null)
        {
            return false;
        }

        bool backendChanged = existingWorker != null && _state.WorkerBackendKind != preferredBackend;
        bool zeroCopyUpgradedAfterGlInit = existingWorker != null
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

        _state.LastCapturedDirtyVersion = dirtyVersion;
        _state.LastCapturedOverrideVersion = request.OverrideVersion;
        _state.LastCapturedView = request.ViewRightHanded;
        _state.LastCapturedProj = request.ProjectionOpenGl;
        _state.LastCapturedWidth = request.PixelWidth;
        _state.LastCapturedHeight = request.PixelHeight;
        _state.LastCapturedGpuOcclusion = request.EnableGpuOcclusionCulling;

        if (overrideVersionChanged && !_state.HasMoreToPrepare && HasUnpreparedVisibleItem(request))
        {
            _state.HasMoreToPrepare = true;
        }

        RequeueDeferredFastMeshes(request.Snapshot);
        UpdateStreamingPriorityAndEviction(request, isNewSnapshot, cameraOrViewportChanged);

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

    private void UpdateStreamingPriorityAndEviction(
        Scene3DShaderViewRequest request,
        bool isNewSnapshot,
        bool cameraOrViewportChanged)
    {
        if (!isNewSnapshot && !cameraOrViewportChanged && _state.StreamingPriority.HasCameraState)
        {
            return;
        }

        long nowTs = Stopwatch.GetTimestamp();
        bool useWalkAnchor = _walkEnvelope.IsActive && IsFiniteVector(_walkEnvelope.Origin);
        Vector3 anchorPos = useWalkAnchor ? _walkEnvelope.Origin : request.EyeRightHanded;
        Vector3 velocity = Vector3.Zero;
        if (useWalkAnchor)
        {
            velocity = IsFiniteVector(_walkEnvelope.Velocity) ? _walkEnvelope.Velocity : Vector3.Zero;
        }
        else if (!isNewSnapshot && _hasLastStreamingCameraPos)
        {
            double dt = (nowTs - _lastStreamingCameraTimestamp) / (double)Stopwatch.Frequency;
            if (dt > 1e-4 && dt < 5.0)
            {
                velocity = (anchorPos - _lastStreamingCameraPos) / (float)dt;
            }
            else
            {
                velocity = _lastStreamingVelocity;
            }
        }
        _lastStreamingCameraPos = anchorPos;
        _lastStreamingCameraTimestamp = nowTs;
        _lastStreamingVelocity = velocity;
        _hasLastStreamingCameraPos = true;

        var v = request.ViewRightHanded;
        var forward = new Vector3(-v.M13, -v.M23, -v.M33);
        if (forward.LengthSquared() > 1e-8f)
        {
            forward = Vector3.Normalize(forward);
        }
        else
        {
            forward = -Vector3.UnitZ;
        }

        var frustum = ViewFrustum.FromViewProjection(request.ViewRightHanded * request.ProjectionOpenGl);
        var cameraState = new SceneStreamingCameraState(
            Position: anchorPos,
            Forward: forward,
            Velocity: velocity,
            Frustum: frustum,
            SelectedItemIndices: _selectedItemIndices,
            WalkEnvelope: _walkEnvelope);

        var priorityUpdate = _state.StreamingPriority.UpdateCameraState(cameraState);
        if (priorityUpdate.Reprioritized)
        {
            var snapshot = request.Snapshot;
            var visibleCopy = request.Items.Count > 0 ? request.Items.ToArray() : Array.Empty<Scene3DShaderViewItem>();
            _state.PreparationOrder = new(() => Scene3DShaderWavePlanner.BuildPreparationOrder(
                snapshot,
                _state.StreamingPriority.OrderVisibleShaderItems(visibleCopy)));
            _state.NextPrepItem = 0;
            _state.HasMoreToPrepare = true;
            _state.NeedsFrameRefresh = true;
        }
        else if ((cameraOrViewportChanged || priorityUpdate.RegionOrSelectionChanged)
            && !_state.HasMoreToPrepare
            && HasUnpreparedVisibleItem(request))
        {
            _state.HasMoreToPrepare = true;
        }

        if (_state.HasRenderedUnifiedFrame)
        {
            bool fastMeshPressure = _state.IsPendingFastMeshUnderPressure;
            long ramTargetBytes = 0L;
            bool systemPressure = !fastMeshPressure && IsSystemMemoryUnderPressure(out ramTargetBytes);
            if ((fastMeshPressure || systemPressure)
                && ElapsedMillisecondsSince(Volatile.Read(ref _lastPressureEvictionTimestamp)) >= MinPressureEvictionCooldownMs)
            {
                long targetBytes = fastMeshPressure
                    ? Math.Max(1L, _state.PendingFastMeshSoftBudgetBytes / 2L)
                    : Math.Max(1L, ramTargetBytes);
                TriggerDistantResourceEviction(targetBytesToFree: targetBytes, forceMemoryPressure: true);
            }
        }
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
        if (Volatile.Read(ref _state.ActivePresentToken) != 0L)
        {
            _state.HasDeferredRenderBehindPresent = true;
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
        long nowTs = Stopwatch.GetTimestamp();
        _state.LastStreamingRenderTimestamp = nowTs;
        if (needsAnimatedRefresh)
        {
            _state.LastAnimatedRenderTimestamp = nowTs;
        }

        bool enableShadows = _host.EnableShadows;
        bool enableSkybox = _host.EnableSkybox;
        bool enableFog = _host.EnableSceneFog;
        bool allowSharedPresent = ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.Direct3D11
            || _host.SupportsZeroCopyD3D11Interop
            || worker.OpenGlViewport != null;
        bool requireVulkanPresent = _state.WorkerUsesVulkanZeroCopy;

        long renderSequence = ++_state.RenderSequence;
        _state.ResizeDebouncer.MarkRenderScheduled(
            request.PixelWidth,
            request.PixelHeight,
            nowTs * (1000.0 / Stopwatch.Frequency));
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
            : worker.ScheduleRender(
                (renderer, renderToken) => _frames.BuildAndRenderFrame(
                    renderer, request, drawState, activeDisplayMode,
                    enableShadows, enableSkybox, enableFog, allowSharedPresent,
                    forceRender, time, renderToken, requireVulkanPresent),
                prepToken);

        var renderExecutionToken = CaptureExecutionToken();
        renderTask.ContinueWith(
            task =>
            {
                if (task.IsCanceled) return;
                var fault = task.Exception;
                if (_host.IsClosingOrClosed)
                {
                    if (fault != null)
                    {
                        LogUnexpectedRenderFault(fault);
                    }
                    return;
                }

                try
                {
                    _host.PostToUi(
                        () => HandleRenderTaskCompletion(task, worker, generation, renderSequence, renderedViewProj, renderExecutionToken),
                        Scene3DUiDispatchPriority.Render);
                }
                catch (Exception ex)
                {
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
        Matrix4x4 renderedViewProj,
        ExecutionContextToken executionToken)
    {
        if (_state.IsSuspendedForHiddenTab
            || generation != _state.Generation
            || _host.IsClosingOrClosed
            || !_host.IsShaderViewEnabled
            || !IsExecutionTokenCurrent(executionToken))
        {
            if (task.IsCompletedSuccessfully) ReleaseUnpresentedFrame(worker, task.Result.Frame);
            return;
        }

        if (task.IsCompletedSuccessfully)
        {
            ApplyRenderedFrameOutcome(task.Result, worker, generation, renderSequence, renderedViewProj);
        }
        else if (task.Exception != null)
        {
            HandleRenderTaskFailure(task.Exception.GetBaseException(), generation);
        }
    }

    private void ApplyRenderedFrameOutcome(
        Scene3DShaderRenderOutcome outcome,
        Scene3DShaderViewWorker worker,
        int generation,
        long renderSequence,
        Matrix4x4 renderedViewProj)
    {
        _state.HasAnimatedVisibleDraws = outcome.HasAnimatedDraw;
        _state.HasUnconvergedTemporalState = outcome.HasUnconvergedTemporalState;
        if (outcome.HasAnimatedDraw && !outcome.Skipped)
        {
            _state.LastAnimatedRenderTimestamp = Stopwatch.GetTimestamp();
        }

        if (outcome.Skipped)
        {
            if (outcome.HasUnconvergedTemporalState)
            {
                _host.EnsureFrameLoopRunning();
            }
            RetriggerIfDirtyAndIdle(worker);
            return;
        }

        if (renderSequence < _state.LastAppliedRenderSequence)
        {
            ReleaseUnpresentedFrame(worker, outcome.Frame);
            return;
        }

        bool hasNativeVulkanFrame = outcome.Frame?.VulkanPresentPacket is { IsZeroCopy: true };
        bool hasNativeD3D11Frame = outcome.Frame is { SharedPresentHandle: not 0 };
        bool hasOpenGlFrame = _host.IsViewportAvailable
            && ReferenceEquals(worker.OpenGlViewport, _host.SharedOpenGlViewport)
            && (outcome.Frame?.VulkanPresentPacket is not { } packet || _host.IsRequestedVulkanSize(packet));
        if (!_host.IsCompositeAllowed(_host.GetActiveDisplayMode())
            || _host.IsMeshDebugModeActive
            || (!hasNativeVulkanFrame && !hasNativeD3D11Frame && !hasOpenGlFrame))
        {
            ReleaseUnpresentedFrame(worker, outcome.Frame);
            _state.NeedsFrameRefresh = true;
            return;
        }

        _state.LastAppliedRenderSequence = renderSequence;
        _state.ConsecutiveSharedBusyCount = 0;
        _state.ConsecutivePresentBusyCount = 0;
        _state.DeferredPresentRetry = false;
        _host.CancelDeferredPresentRetry();
        if (outcome.Frame != null)
        {
            _state.HasRenderedUnifiedFrame = true;
        }
        _state.LastRealDrawCount = outcome.RealDrawCount;
        _state.LastFallbackDrawCount = outcome.FallbackDrawCount;

        PresentRenderedFrame(outcome.Frame, worker, generation, renderedViewProj, hasNativeD3D11Frame, hasNativeVulkanFrame);
        UpdateStatus(outcome.Frame?.RenderedItemIndices.Count ?? 0, force: false);
        if (outcome.HasUnconvergedTemporalState || outcome.HasAnimatedDraw)
        {
            _host.EnsureFrameLoopRunning();
        }
        RetriggerIfDirtyAndIdle(worker);
    }

    private void PresentRenderedFrame(
        Scene3DShaderFrame? frame,
        Scene3DShaderViewWorker worker,
        int generation,
        Matrix4x4 renderedViewProj,
        bool hasNativeD3D11Frame,
        bool hasNativeVulkanFrame)
    {
        var preferred = ShaderPreviewRendererFactory.Default.PreferredBackend;
        if (hasNativeD3D11Frame && preferred == ShaderPreviewBackendKind.Direct3D11)
        {
            PrepareNativeHostVisibility(generation);
            long presentSeq = ++_state.LatestD3D11PresentSeq;
            long presentToken = Interlocked.Increment(ref _state.NextPresentToken);
            Volatile.Write(ref _activePresentStartedTimestamp, Stopwatch.GetTimestamp());
            Volatile.Write(ref _state.ActivePresentToken, presentToken);
            Task presentTask = _host.PresentD3D11FrameAsync(frame!, worker.DeviceAdapterLuid, generation, presentSeq);
            ObserveInFlightPresentTask(presentTask, presentToken, generation, "PresentD3D11Frame");
        }
        else if (hasNativeVulkanFrame && preferred == ShaderPreviewBackendKind.Vulkan && frame?.VulkanPresentPacket is { } vulkanPacket)
        {
            PrepareNativeHostVisibility(generation);
            long presentSeq = ++_state.LatestVulkanPresentSeq;
            long presentToken = Interlocked.Increment(ref _state.NextPresentToken);
            Volatile.Write(ref _activePresentStartedTimestamp, Stopwatch.GetTimestamp());
            Volatile.Write(ref _state.ActivePresentToken, presentToken);
            Task presentTask = _host.PresentVulkanFrameAsync(vulkanPacket, worker, generation, presentSeq);
            ObserveInFlightPresentTask(presentTask, presentToken, generation, "PresentVulkanFrame");
        }
        else
        {
            _host.NativeScenePresentationActive = false;
            _host.SetShaderFrame(frame, renderedViewProj);
            if (_host.IsGpuPreviewHostVisible)
            {
                _host.IsGpuPreviewHostVisible = false;
            }
            _host.SyncOverlayHostVisibility(allowOverlay: false);
        }
    }

    private void ObserveInFlightPresentTask(Task presentTask, long presentToken, int generation, string operationName)
    {
        if (presentTask.IsCompleted)
        {
            CompleteInFlightPresent(presentToken, generation, postWakeIfNeeded: false);
            AsyncTaskObserver.Observe(presentTask, operationName);
            return;
        }

        AsyncTaskObserver.Observe(presentTask, operationName);
        _ = presentTask.ContinueWith(
            _ => CompleteInFlightPresent(presentToken, generation, postWakeIfNeeded: true),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CompleteInFlightPresent(long presentToken, int generation, bool postWakeIfNeeded)
    {
        if (Interlocked.CompareExchange(ref _state.ActivePresentToken, 0L, presentToken) == presentToken)
        {
            Volatile.Write(ref _activePresentStartedTimestamp, 0L);
        }
        if (!postWakeIfNeeded || _host.IsClosingOrClosed || _state.IsSuspendedForHiddenTab)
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

            if (ShouldKeepFrameLoopAlive())
            {
                _host.EnsureFrameLoopRunning();
                Tick();
            }
        }, Scene3DUiDispatchPriority.Render);
    }

    private void PrepareNativeHostVisibility(int generation)
    {
        _host.NativeScenePresentationActive = true;
        _host.SetShaderFrame(null);
        if (_state.PresentedGeneration == generation)
        {
            if (!_host.IsGpuPreviewHostVisible)
            {
                _host.IsGpuPreviewHostVisible = true;
            }
            _host.SyncOverlayHostVisibility(allowOverlay: true);
        }
    }

    private void RetriggerIfDirtyAndIdle(Scene3DShaderViewWorker worker)
    {
        if (ReferenceEquals(worker, _state.Worker)
            && !worker.IsRenderBusy
            && Volatile.Read(ref _state.ActivePresentToken) == 0L
            && (_state.NeedsFrameRefresh
                || (_host.IsViewportAvailable && _host.GetDirtyVersion() != _state.LastCapturedDirtyVersion)))
        {
            Tick();
        }
    }

    private void HandleRenderTaskFailure(Exception baseEx, int generation)
    {
        if (baseEx is OperationCanceledException)
        {
            return;
        }

        if (baseEx is OpenGlPreviewDevice.OpenGlPresentBusyException or VulkanPresentBusyException)
        {
            _state.NeedsFrameRefresh = true;
            _state.DeferredPresentRetry = true;
            _state.ConsecutivePresentBusyCount++;
            int retryDelayMs = Math.Min(64, 4 << Math.Min(4, _state.ConsecutivePresentBusyCount - 1));
            _host.ScheduleDeferredPresentRetry(generation, retryDelayMs);
            return;
        }

        if (baseEx is D3D11SharedPresentBusyException)
        {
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

        if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(baseEx))
        {
            HandleFatalDeviceFailure(generation, baseEx.Message);
        }
        else
        {
            LogWarningOnce(
                "render-transient",
                baseEx.Message,
                $"Scene shader view frame skipped after transient error: {baseEx.Message}");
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
        Volatile.Write(ref _state.ActivePresentToken, 0L);
        Volatile.Write(ref _activePresentStartedTimestamp, 0L);
        _state.HasDeferredRenderBehindPresent = false;
        _state.HasUnconvergedTemporalState = false;
        _state.DeferredPresentRetry = false;
        _state.ConsecutivePresentBusyCount = 0;
        _host.CancelDeferredPresentRetry();
        _host.InvalidatePendingSurfacePresents();

        var prepToken = _state.ReplacePrepCts(new CancellationTokenSource())!.Token;
        _host.SetShaderFrame(null);

        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        Task<bool>? surfaceInitTask = null;
        if (preferredBackend is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan
            && !_host.IsGpuSurfaceReadyForBackend(preferredBackend.Value)
            && _host.CanPreInitializeGpuSurface(preferredBackend.Value))
        {
            surfaceInitTask = _host.TryPrepareGpuSurfaceAsync(preferredBackend.Value);
        }

        bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
        long? desiredPreferredLuid = preferredBackend.HasValue
            ? (_host.GetGpuSurfaceAdapterLuid(preferredBackend.Value) ?? (useVulkan ? null : _host.PreferredD3D11AdapterLuid))
            : (useVulkan ? null : _host.PreferredD3D11AdapterLuid);
        bool desiredEnableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
            || _host.SupportsZeroCopyD3D11Interop;
        var currentOpenGlViewport = _host.SharedOpenGlViewport;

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
                    : (currentOpenGlViewport is { IsActive: true } && ReferenceEquals(oldWorker?.OpenGlViewport, currentOpenGlViewport)),
                workerUsesVulkanZeroCopy: _state.WorkerUsesVulkanZeroCopy,
                workerCreatedWithSharedPresent: _state.WorkerCreatedWithSharedPresent,
                desiredEnableSharedPresent: desiredEnableSharedPresent,
                workerAdapterLuid: _state.WorkerAdapterLuid,
                desiredAdapterLuid: desiredPreferredLuid);

        var (teardownTask, recycleResetState) = ScheduleTransitionTeardownOrRecycle(
            oldWorker, oldSession, canRecycleWorker);

        bool preserveStreamCache = ReferenceEquals(_state.StreamUsageMap?.Snapshot, snapshot);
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
        AsyncTaskObserver.Observe(
            CompleteSceneTransitionAsync(teardownTask, surfaceInitTask, snapshot, request, generation, prepToken, transitionExecutionToken, recycleResetState),
            "CompleteSceneTransition");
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
        if (surfaceInitTask != null)
        {
            try { await surfaceInitTask.ConfigureAwait(true); } catch { }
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
            return;
        }

        _state.AssetSession = new Scene3DShaderAssetSession(
            _host.AssetsManager,
            _host.ResolveDiskPath,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            isProjectScanComplete: _host.IsProjectScanComplete);
        _state.Snapshot = snapshot;
        _state.StreamingPriority.BindSnapshot(snapshot);
        _hasLastStreamingCameraPos = false;
        _lastStreamingVelocity = Vector3.Zero;
        var initialViewCopy = request.Items.Count > 0 ? request.Items.ToArray() : Array.Empty<Scene3DShaderViewItem>();
        _state.PreparationOrder = new(() => Scene3DShaderWavePlanner.BuildPreparationOrder(
            snapshot,
            _state.StreamingPriority.OrderVisibleShaderItems(initialViewCopy)));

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
        bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
        long? preferredLuid = preferredBackend.HasValue
            ? (_host.GetGpuSurfaceAdapterLuid(preferredBackend.Value) ?? (useVulkan ? null : _host.PreferredD3D11AdapterLuid))
            : (useVulkan ? null : _host.PreferredD3D11AdapterLuid);
        bool enableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
            || _host.SupportsZeroCopyD3D11Interop;

        if (useVulkan)
        {
            _state.Worker = Scene3DShaderViewWorker.CreateForVulkan(
                new VulkanContextOptions(PreferredAdapterLuid: preferredLuid),
                enableZeroCopyPresent: true);
            _state.WorkerBackendKind = ShaderPreviewBackendKind.Vulkan;
            _state.WorkerCreatedWithSharedPresent = false;
            _state.WorkerAdapterLuid = preferredLuid;
            _state.WorkerUsesVulkanZeroCopy = true;
            return true;
        }

        if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
        {
            if (_host.SharedOpenGlViewport is not { IsActive: true } viewport)
            {
                return false;
            }

            _state.Worker = new Scene3DShaderViewWorker(viewport);
            _state.WorkerBackendKind = ShaderPreviewBackendKind.OpenGL;
            _state.WorkerCreatedWithSharedPresent = false;
            _state.WorkerUsesVulkanZeroCopy = false;
            _state.WorkerAdapterLuid = null;
            return true;
        }

        _state.WorkerBackendKind = preferredBackend;
        _state.WorkerCreatedWithSharedPresent = enableSharedPresent;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerAdapterLuid = preferredLuid;
        _state.Worker = new Scene3DShaderViewWorker(() => CreateSceneRenderer(preferredLuid, enableSharedPresent));
        return true;
    }

    private static D3D11ShaderPreviewRenderer.SceneRenderer CreateSceneRenderer(
        long? preferredAdapterLuid,
        bool enableSharedPresent)
    {
        try
        {
            return new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid, enableSharedPresent, singleThreaded: true);
        }
        catch (Exception ex)
        {
            throw new Scene3DShaderDeviceInitializationException(ex.Message, ex);
        }
    }

    private bool HasUnpreparedVisibleItem(Scene3DShaderViewRequest request)
    {
        var items = request.Items;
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
            var item = items[i].Item;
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
                if (_state.DeferredInactiveLightmaps is { Count: > 0 } deferredLms)
                {
                    _environment.StartDeferredLightmapsAsync(worker, session, deferredLms, generation, prepToken);
                }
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
            CurrentVisibleItems: request.Items.Count > 0 ? request.Items.ToArray() : Array.Empty<Scene3DShaderViewItem>(),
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
        using var batchCts = _state.StreamingPriority.CreateLinkedBatchCts(prepToken);
        var waveToken = batchCts.Token;

        await Scene3DShaderWavePlanner.RunPrepWaveWithGuaranteedCompletionAsync(
            waveWork: () => _waves.ExecuteAsync(worker, session, input, acc, waveToken),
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
        bool hasStandaloneToRelease = session != null && session.OpenStandaloneFileCount > 0;
        bool needsOneTimeIdleCompact = _state.IdleCompactedGeneration != generation;
        if (!hasStandaloneToRelease && !needsOneTimeIdleCompact)
        {
            return;
        }

        _state.IdleCompactedGeneration = generation;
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

        LogWarningOnce("device-init", reason, $"Scene shader view device initialization failed: {reason}");
        _state.DeviceFailed = true;
        Stop();
        _state.ShaderEnabledFlag = false;
        _host.SetShaderViewStatusText("Real shaders unavailable: GPU shader backend could not be initialized.");
    }

    private void UpdateStatus(int renderedCount, bool force)
    {
        if (!_host.IsShaderViewEnabled) return;

        _state.LastRenderedCount = renderedCount;
        long now = Stopwatch.GetTimestamp();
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

    private static double ElapsedMillisecondsSince(long startTimestamp, long nowTimestamp = 0)
    {
        if (startTimestamp <= 0)
        {
            return double.PositiveInfinity;
        }

        long now = nowTimestamp > 0 ? nowTimestamp : Stopwatch.GetTimestamp();
        long elapsed = now - startTimestamp;
        return elapsed <= 0 ? 0.0 : elapsed * 1000.0 / Stopwatch.Frequency;
    }

    public void Dispose() => _state.Dispose();
}
