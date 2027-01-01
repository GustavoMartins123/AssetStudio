#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Models;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AssetStudio.Avalonia;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

public partial class MainWindow : ISceneRenderingHost
{
    internal const int Scene3DShaderViewIntervalMs = Scene3DShaderViewSessionState.ViewIntervalMs;
    internal static readonly DispatcherPriority Scene3DShaderWaveCompletionPriority = DispatcherPriority.Normal;

    private sealed class Scene3DRafCallbackSlot
    {
        private readonly MainWindow _owner;
        public readonly long Generation;
        public readonly Action<TimeSpan> Callback;

        public Scene3DRafCallbackSlot(MainWindow owner, long generation)
        {
            _owner = owner;
            Generation = generation;
            Callback = _ => _owner.OnScene3DShaderAnimationFrame(Generation);
        }
    }

    private SceneRenderingCoordinator? _sceneRenderingCoordinator;
    private readonly SceneSurfaceOwner _sceneSurfaces = new();
    private DispatcherTimer? _scene3DShaderTimer;
    private DispatcherTimer? _deferredPresentRetryTimer;
    private Scene3DRafCallbackSlot? _activeScene3DRafSlot;
    private Scene3DShaderAssetSession? _lastWalkProtectedAssetSession;
    private int _deferredPresentRetryGeneration;
    private bool _scene3DShaderHooksAttached;
    private bool _scene3DShaderGlHooksAttached;

    private SceneRenderingCoordinator SceneRendering
    {
        get
        {
            var coordinator = _sceneRenderingCoordinator ??= new SceneRenderingCoordinator(
                new Scene3DShaderViewSessionState(),
                this,
                shaderSceneCache: _projectSessionScope?.ShaderSceneCache,
                executionTokenProvider: () => CaptureCurrentExecutionToken());
            coordinator.SessionShaderCache = _projectSessionScope?.ShaderSceneCache;
            return coordinator;
        }
    }

    private void SyncSceneRenderingSessionCache()
    {
        if (_sceneRenderingCoordinator != null)
        {
            _sceneRenderingCoordinator.SessionShaderCache = _projectSessionScope?.ShaderSceneCache;
        }
    }

    private bool _deferScene3DShaderViewStartDuringSceneLoad =>
        _sceneRenderingCoordinator?.State.DeferShaderViewStartDuringSceneLoad ?? false;

    private Scene3DPreviewSnapshot? _scene3DShaderSnapshot =>
        _sceneRenderingCoordinator?.State.Snapshot;

    private Scene3DShaderViewWorker? _scene3DShaderWorker =>
        _sceneRenderingCoordinator?.State.Worker;

    private Scene3DShaderAssetSession? _scene3DShaderAssetSession =>
        _sceneRenderingCoordinator?.State.AssetSession;

    private void InitializeScene3DShaderViewHooks()
    {
        if (_scene3DShaderHooksAttached)
        {
            EnsureScene3DShaderGlHooksAttached();
            return;
        }

        _scene3DShaderHooksAttached = true;
        SceneRendering.State.ShaderEnabledFlag = ViewModel.Scene3DPreview.IsShaderViewEnabled;
        ViewModel.Scene3DPreview.ShaderViewToggled += OnScene3DShaderViewToggled;
        ViewModel.Scene3DPreview.ShaderViewSceneResetRequested += OnScene3DShaderViewSceneResetRequested;
        ViewModel.Scene3DPreview.ShaderOptionsChanged += OnScene3DShaderOptionsChanged;
        ViewModel.Scene3DPreview.MeshDebugModeChanged += OnScene3DMeshDebugModeChanged;
        ViewModel.Scene3DPreview.WalkModeChanged += OnScene3DWalkModeChanged;
        ViewModel.Scene3DPreview.WalkSettingsChanged += OnScene3DWalkSettingsChanged;
        ViewModel.Scene3DPreview.PropertyChanged += OnScene3DPreviewPropertyChanged;
        EnsureScene3DShaderGlHooksAttached();
        SyncSelectedSceneItemToCoordinator(SceneRendering);

        if (ViewModel.Scene3DPreview.IsSceneModeActive && ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            StartScene3DShaderView();
        }
    }

    private void UnwireScene3DShaderViewHooks()
    {
        if (_scene3DShaderHooksAttached)
        {
            _scene3DShaderHooksAttached = false;
            ViewModel.Scene3DPreview.ShaderViewToggled -= OnScene3DShaderViewToggled;
            ViewModel.Scene3DPreview.ShaderViewSceneResetRequested -= OnScene3DShaderViewSceneResetRequested;
            ViewModel.Scene3DPreview.ShaderOptionsChanged -= OnScene3DShaderOptionsChanged;
            ViewModel.Scene3DPreview.MeshDebugModeChanged -= OnScene3DMeshDebugModeChanged;
            ViewModel.Scene3DPreview.WalkModeChanged -= OnScene3DWalkModeChanged;
            ViewModel.Scene3DPreview.WalkSettingsChanged -= OnScene3DWalkSettingsChanged;
            ViewModel.Scene3DPreview.PropertyChanged -= OnScene3DPreviewPropertyChanged;
        }

        ClearStreamingContext();
        UnwireScene3DShaderGlHooks();
        StopAndDetachScene3DShaderTimer();
    }

    private void ClearStreamingContext() => _lastWalkProtectedAssetSession = null;
    private void BindStreamingContext(SceneRenderingCoordinator coordinator) => SyncSelectedSceneItemToCoordinator(coordinator);
    private void SyncSelectedSceneItemToCoordinator(SceneRenderingCoordinator coordinator) =>
        coordinator.UpdateSelectedItems(ViewModel.Scene3DPreview.SelectedItem is { Index: >= 0 } selected ? new HashSet<int> { selected.Index } : null);

    private void ApplyWalkCollisionProtection(AssetStudio.Models.WalkCollisionEnvelope envelope, IReadOnlyCollection<string> bundlePaths)
    {
        _sceneRenderingCoordinator?.UpdateWalkCollisionEnvelope(envelope);
        var session = _scene3DShaderAssetSession;
        session?.SetProtectedBundlePaths(bundlePaths);
        _lastWalkProtectedAssetSession = session;
    }

    private void SyncWalkCollisionProtection()
    {
        var control = GLPreviewControl;
        bool active = control?.IsWalkModeActive == true;
        ApplyWalkCollisionProtection(active ? control!.CurrentWalkCollisionEnvelope : default, active ? control!.ProtectedWalkBundlePaths : Array.Empty<string>());
    }

    private void OnScene3DShaderViewToggled(bool enabled)
    {
        if (enabled)
        {
            if (_sceneRenderingCoordinator is { } coordinator) { BindStreamingContext(coordinator); coordinator.OnShaderViewToggled(true); SyncWalkCollisionProtection(); }
            return;
        }
        _sceneRenderingCoordinator?.OnShaderViewToggled(false);
        ClearStreamingContext();
    }

    private void OnScene3DShaderViewSceneResetRequested() => _sceneRenderingCoordinator?.OnSceneResetRequested();
    private void OnScene3DShaderOptionsChanged() => _sceneRenderingCoordinator?.OnOptionsChanged();
    private void OnScene3DMeshDebugModeChanged(Scene3DMeshDebugMode _) => _sceneRenderingCoordinator?.OnOptionsChanged();
    private void OnScene3DPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.Scene3DPreview.SelectedItem) && _sceneRenderingCoordinator is { } c) SyncSelectedSceneItemToCoordinator(c);
    }
    private void OnScene3DWalkCollisionEnvelopeChanged(AssetStudio.Models.WalkCollisionEnvelope envelope, IReadOnlyCollection<Scene3DRegionKey> _, IReadOnlyCollection<string> protectedBundlePaths) =>
        ApplyWalkCollisionProtection(envelope, protectedBundlePaths);

    private void OnScene3DWalkModeChanged(bool enabled)
    {
        GLPreviewControl?.SyncScene3DSettingsFromViewModel();
        if (ViewModel.Scene3DPreview.IsShaderViewEnabled) _sceneRenderingCoordinator?.OnOptionsChanged();
        SyncWalkCollisionProtection();
        if (enabled) Dispatcher.UIThread.Post(() => GLPreviewControl?.Focus(), DispatcherPriority.Input);
    }

    private void OnScene3DWalkSettingsChanged()
    {
        if (ViewModel.Scene3DPreview.IsWalkModeEnabled)
            Dispatcher.UIThread.Post(() => { if (ViewModel.Scene3DPreview.IsWalkModeEnabled) GLPreviewControl?.Focus(); }, DispatcherPriority.Input);
    }

    private void OnSceneShaderLiveUpdateRequested() => _sceneRenderingCoordinator?.OnLiveUpdateRequested();
    private TerrainData? ResolveScene3DTerrainDataEphemeral(string sourceFileName, long pathId) => _sceneRenderingCoordinator?.ResolveTerrainDataEphemeral(sourceFileName, pathId);
    private Mesh? ResolveScene3DMeshForDebugEphemeral(Scene3DUniqueMesh unique) => _sceneRenderingCoordinator?.ResolveMeshForDebugEphemeral(unique);

    private void EnsureScene3DShaderGlHooksAttached()
    {
        if (_scene3DShaderGlHooksAttached || GLPreviewControl == null)
        {
            return;
        }

        _scene3DShaderGlHooksAttached = true;
        GLPreviewControl.SceneShaderLiveUpdateRequested += OnSceneShaderLiveUpdateRequested;
        GLPreviewControl.Scene3DMeshBatchReceived += OnScene3DShaderStreamedMeshBatch;
        GLPreviewControl.Scene3DGlFallbackSyncRequested += OnScene3DGlFallbackSyncRequested;
        GLPreviewControl.WalkCollisionEnvelopeChanged += OnScene3DWalkCollisionEnvelopeChanged;
        GLPreviewControl.Scene3DGpuPickAsync = PickScene3DItemOnGpuAsync;
        GLPreviewControl.Scene3DResolveTerrainData = ResolveScene3DTerrainDataEphemeral;
        GLPreviewControl.Scene3DResolveMeshForDebug = ResolveScene3DMeshForDebugEphemeral;
    }

    private void UnwireScene3DShaderGlHooks()
    {
        if (!_scene3DShaderGlHooksAttached)
        {
            return;
        }

        _scene3DShaderGlHooksAttached = false;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.SceneShaderLiveUpdateRequested -= OnSceneShaderLiveUpdateRequested;
            GLPreviewControl.Scene3DMeshBatchReceived -= OnScene3DShaderStreamedMeshBatch;
            GLPreviewControl.Scene3DGlFallbackSyncRequested -= OnScene3DGlFallbackSyncRequested;
            GLPreviewControl.WalkCollisionEnvelopeChanged -= OnScene3DWalkCollisionEnvelopeChanged;
            GLPreviewControl.Scene3DGpuPickAsync = null;
            GLPreviewControl.Scene3DResolveTerrainData = null;
            GLPreviewControl.Scene3DResolveMeshForDebug = null;
        }
    }

    private void StopAndDetachScene3DShaderTimer()
    {
        if (_scene3DShaderTimer != null)
        {
            _scene3DShaderTimer.Stop();
            _scene3DShaderTimer.Tick -= OnScene3DShaderTimerTick;
            _scene3DShaderTimer = null;
        }
        if (_deferredPresentRetryTimer != null)
        {
            _deferredPresentRetryTimer.Stop();
            _deferredPresentRetryTimer.Tick -= OnDeferredPresentRetryTimerTick;
            _deferredPresentRetryTimer = null;
        }
        _activeScene3DRafSlot = null;
    }

    private void ScheduleDeferredPresentRetry(int generation, int delayMs)
    {
        if (IsWindowClosingOrClosed
            || _sceneRenderingCoordinator?.State.IsSuspendedForHiddenTab == true
            || WindowState == WindowState.Minimized
            || !IsVisible)
        {
            return;
        }

        _deferredPresentRetryGeneration = generation;
        if (_deferredPresentRetryTimer == null)
        {
            _deferredPresentRetryTimer = new DispatcherTimer();
            _deferredPresentRetryTimer.Tick += OnDeferredPresentRetryTimerTick;
        }

        _deferredPresentRetryTimer.Stop();
        _deferredPresentRetryTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
        _deferredPresentRetryTimer.Start();
    }

    private void CancelDeferredPresentRetry() => _deferredPresentRetryTimer?.Stop();

    private void OnDeferredPresentRetryTimerTick(object? sender, EventArgs e)
    {
        _deferredPresentRetryTimer?.Stop();
        if (!IsWindowClosingOrClosed && WindowState != WindowState.Minimized && IsVisible)
            _sceneRenderingCoordinator?.WakeDeferredPresentRetryIfNeeded(_deferredPresentRetryGeneration);
    }

    private Task<MeshPreviewControl.Scene3DGpuPickOutcome?> PickScene3DItemOnGpuAsync(
        MeshPreviewControl.Scene3DGpuPickRequest request, CancellationToken cancellationToken) =>
        SceneRendering.PickItemOnGpuAsync(request, cancellationToken);

    private bool CanResumeShaderView(bool requireSnapshot) =>
        !IsWindowClosingOrClosed && ViewModel.Scene3DPreview.IsSceneModeActive
        && ViewModel.Scene3DPreview.IsShaderViewEnabled && ViewModel.Scene3DPreview.IsShaderViewAvailable
        && (!requireSnapshot || ViewModel.Scene3DPreview.CurrentSnapshot != null);

    private void PauseScene3DShaderViewForSceneTransition() => SceneRendering.PauseForSceneTransition();
    private void BeginScene3DShaderViewSceneTransition() => SceneRendering.BeginSceneTransition();
    private void EndScene3DShaderViewSceneTransition()
    {
        var c = SceneRendering;
        if (CanResumeShaderView(requireSnapshot: false)) { BindStreamingContext(c); c.EndSceneTransition(); SyncWalkCollisionProtection(); return; }
        c.EndSceneTransition();
    }

    private void ResumeScene3DShaderViewAfterAbortedTransition()
    {
        var c = SceneRendering;
        if (CanResumeShaderView(requireSnapshot: true)) { BindStreamingContext(c); c.ResumeAfterAbortedTransition(); SyncWalkCollisionProtection(); return; }
        c.ResumeAfterAbortedTransition();
        ClearStreamingContext();
    }

    private void StartScene3DShaderView()
    {
        EnsureScene3DShaderGlHooksAttached();
        var c = SceneRendering;
        BindStreamingContext(c);
        c.Start();
        SyncWalkCollisionProtection();
    }

    private void StopScene3DShaderView(bool synchronousDispose = false) { _sceneRenderingCoordinator?.Stop(synchronousDispose); ClearStreamingContext(); }

    private async Task CloseSceneGpuPresentationAsync()
    {
        ClearStreamingContext();
        var coordinator = _sceneRenderingCoordinator;
        if (coordinator == null) { await ResetSceneGpuSurfaceAsync().ConfigureAwait(true); return; }
        coordinator.Stop(synchronousDispose: true);
        _sceneRenderingCoordinator = null;
        try { await coordinator.State.TransitionGate.CurrentTeardownTask.ConfigureAwait(true); }
        finally { coordinator.Dispose(); }
    }

    private void SyncWalkProtectionIfNeeded()
    {
        if (_sceneRenderingCoordinator != null && !ReferenceEquals(_lastWalkProtectedAssetSession, _scene3DShaderAssetSession)) SyncWalkCollisionProtection();
    }

    private void TickScene3DShaderView()
    {
        SyncWalkProtectionIfNeeded();
        _sceneRenderingCoordinator?.Tick();
    }
    private void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot) => _sceneRenderingCoordinator?.OnMeshStreamingCompleted(snapshot);

    internal void OnScene3DShaderStreamedMeshBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch) =>
        SceneRendering.OnStreamedMeshBatch(snapshot, batch);

    private void StartScene3DShaderFrameLoop()
    {
        var state = SceneRendering.State;
        if (state.IsSuspendedForHiddenTab
            || IsWindowClosingOrClosed
            || WindowState == WindowState.Minimized
            || !IsVisible)
        {
            return;
        }

        state.ActiveExecutionToken = CaptureCurrentExecutionToken(includeActiveTab: false);
        state.RafActive = true;
        state.RafGeneration++;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.IsShaderHostLoopDrivingNavigation = true;
        }
        ScheduleNextScene3DShaderFrame(explicitDelayMs: 0);
    }

    private void EnsureScene3DShaderFrameLoopRunning()
    {
        if (SceneRendering.State.IsSuspendedForHiddenTab
            || IsWindowClosingOrClosed
            || WindowState == WindowState.Minimized
            || !IsVisible)
        {
            return;
        }

        if (!SceneRendering.State.RafActive)
        {
            StartScene3DShaderFrameLoop();
            return;
        }

        if (GLPreviewControl != null)
        {
            GLPreviewControl.IsShaderHostLoopDrivingNavigation = true;
        }
        ScheduleNextScene3DShaderFrame(explicitDelayMs: 0);
    }

    private void StopScene3DShaderFrameLoop()
    {
        if (_sceneRenderingCoordinator != null)
        {
            var state = _sceneRenderingCoordinator.State;
            state.RafActive = false;
            Volatile.Write(ref state.ScheduledRafGeneration, 0);
            state.RafGeneration++;
        }
        _scene3DShaderTimer?.Stop();
        if (GLPreviewControl != null)
        {
            bool handOffToLocalNav = !IsWindowClosingOrClosed
                && WindowState != WindowState.Minimized
                && IsVisible
                && _sceneRenderingCoordinator?.State.IsSuspendedForHiddenTab != true
                && !GLPreviewControl.IsScene3DRenderingPaused;
            GLPreviewControl.IsShaderHostLoopDrivingNavigation = false;
            if (handOffToLocalNav)
            {
                GLPreviewControl.ResumeLocalNavigationLoopIfNeeded();
            }
        }
    }

    private void ScheduleNextScene3DShaderFrame(int? explicitDelayMs = null)
    {
        var state = SceneRendering.State;
        if (!state.RafActive
            || state.IsSuspendedForHiddenTab
            || IsWindowClosingOrClosed
            || WindowState == WindowState.Minimized
            || !IsVisible)
        {
            return;
        }

        int delayMs = explicitDelayMs ?? (_sceneRenderingCoordinator?.GetNextFrameLoopDelayMs() ?? -1);
        if (delayMs < 0)
        {
            StopScene3DShaderFrameLoop();
            return;
        }

        if (delayMs > 0)
        {
            Volatile.Write(ref state.ScheduledRafGeneration, 0);
            _scene3DShaderTimer ??= CreateScene3DShaderTimer();
            _scene3DShaderTimer.Stop();
            _scene3DShaderTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
            _scene3DShaderTimer.Start();
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel != null)
        {
            if (_scene3DShaderTimer != null && _scene3DShaderTimer.IsEnabled)
            {
                _scene3DShaderTimer.Stop();
            }

            long generation = state.RafGeneration;
            if (SceneRenderingCoordinator.TryArmRafGeneration(state.RafActive, generation, ref state.ScheduledRafGeneration))
            {
                var slot = _activeScene3DRafSlot;
                if (slot == null || slot.Generation != generation)
                {
                    slot = new Scene3DRafCallbackSlot(this, generation);
                    _activeScene3DRafSlot = slot;
                }
                topLevel.RequestAnimationFrame(slot.Callback);
            }
            return;
        }

        _scene3DShaderTimer ??= CreateScene3DShaderTimer();
        _scene3DShaderTimer.Interval = TimeSpan.FromMilliseconds(Scene3DShaderViewIntervalMs);
        if (!_scene3DShaderTimer.IsEnabled)
        {
            _scene3DShaderTimer.Start();
        }
    }

    private void OnScene3DShaderAnimationFrame(long generation)
    {
        if (_sceneRenderingCoordinator == null)
        {
            return;
        }

        var state = _sceneRenderingCoordinator.State;
        if (IsWindowClosingOrClosed
            || state.IsSuspendedForHiddenTab
            || WindowState == WindowState.Minimized
            || !IsVisible
            || !IsExecutionTokenCurrentForActiveContext(state.ActiveExecutionToken))
        {
            StopScene3DShaderFrameLoop();
            return;
        }

        if (!SceneRenderingCoordinator.TryConsumeRafCallback(
                state.RafActive,
                generation,
                state.RafGeneration,
                ref state.ScheduledRafGeneration))
        {
            return;
        }

        if (GLPreviewControl is { IsScene3DRenderingPaused: true })
        {
            StopScene3DShaderFrameLoop();
            return;
        }

        GLPreviewControl?.StepActiveNavigationFrameFromHost();
        SyncWalkProtectionIfNeeded();
        _sceneRenderingCoordinator.Tick();

        if (state.RafActive && !state.IsSuspendedForHiddenTab && generation == state.RafGeneration)
        {
            int nextDelayMs = _sceneRenderingCoordinator.GetNextFrameLoopDelayMs();
            if (nextDelayMs < 0)
            {
                StopScene3DShaderFrameLoop();
            }
            else
            {
                ScheduleNextScene3DShaderFrame(nextDelayMs);
            }
        }
    }

    private DispatcherTimer CreateScene3DShaderTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DShaderViewIntervalMs) };
        timer.Tick += OnScene3DShaderTimerTick;
        return timer;
    }

    private void OnScene3DShaderTimerTick(object? sender, EventArgs e)
    {
        if (IsWindowClosingOrClosed
            || _sceneRenderingCoordinator?.State.IsSuspendedForHiddenTab == true
            || WindowState == WindowState.Minimized
            || !IsVisible
            || GLPreviewControl is { IsScene3DRenderingPaused: true })
        {
            StopScene3DShaderFrameLoop();
            return;
        }

        if (TopLevel.GetTopLevel(this) != null)
        {
            _scene3DShaderTimer?.Stop();
        }

        GLPreviewControl?.StepActiveNavigationFrameFromHost();
        TickScene3DShaderView();

        int nextDelayMs = _sceneRenderingCoordinator?.GetNextFrameLoopDelayMs() ?? -1;
        if (nextDelayMs < 0)
        {
            StopScene3DShaderFrameLoop();
        }
        else if (TopLevel.GetTopLevel(this) != null)
        {
            ScheduleNextScene3DShaderFrame(nextDelayMs);
        }
        else if (_scene3DShaderTimer != null)
        {
            var defaultInterval = TimeSpan.FromMilliseconds(Scene3DShaderViewIntervalMs);
            if (_scene3DShaderTimer.Interval != defaultInterval)
            {
                _scene3DShaderTimer.Interval = defaultInterval;
            }
        }
    }

    private Scene3DDisplayMode GetActiveScene3DDisplayMode()
    {
        if (GLPreviewControl != null)
        {
            return GLPreviewControl.ResolveCurrentScene3DDisplayMode();
        }

        int modeIndex = Math.Clamp(
            ViewModel.Scene3DPreview.SelectedDisplayModeIndex,
            0,
            (int)Scene3DDisplayMode.ShadingHeatmap);
        return (Scene3DDisplayMode)modeIndex;
    }

    private void SyncSceneOverlayHostVisibility(bool allowOverlay, bool invalidate = true)
    {
        if (SceneOverlayHost == null)
        {
            return;
        }

        bool hasOverlay = allowOverlay && GLPreviewControl?.HasActiveSceneOverlayContent() == true;
        bool visibilityChanged = SceneOverlayHost.IsVisible != hasOverlay;
        if (visibilityChanged)
        {
            SceneOverlayHost.IsVisible = hasOverlay;
        }
        if (hasOverlay && (invalidate || visibilityChanged))
        {
            GLPreviewControl?.InvalidateSceneOverlay();
        }
    }

    private bool IsSceneGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) =>
        _sceneSurfaces.IsReady(backend);

    private async Task<bool> TryPrepareSceneGpuSurfaceAsync(ShaderPreviewBackendKind backend)
    {
        try
        {
            await EnsureSceneGpuSurfaceAsync(backend).ConfigureAwait(true);
            return true;
        }
        catch (Exception ex)
        {
            SceneRendering.LogWarningOnce(
                "gpu-surface-preinit",
                ex.Message,
                $"Native {backend} preview surface pre-initialization failed: {ex.Message}");
            return false;
        }
    }

    private Task<PreviewGpuSurface> EnsureSceneGpuSurfaceAsync(ShaderPreviewBackendKind backend) =>
        _sceneSurfaces.AcquireAsync(SceneGpuPreviewHost ??
            throw new InvalidOperationException("Native preview host is unavailable."), backend);

    private async Task PresentSceneD3D11FrameAsync(
        Scene3DShaderFrame frame,
        long? rendererAdapterLuid,
        int generation,
        long presentSeq)
    {
        var host = SceneGpuPreviewHost;
        var coordinator = _sceneRenderingCoordinator;
        var capturedToken = CaptureCurrentExecutionToken();
        if (host == null
            || coordinator == null
            || coordinator.State.IsSuspendedForHiddenTab
            || !coordinator.IsPresentGenerationCurrent(generation)
            || presentSeq != coordinator.State.LatestD3D11PresentSeq)
        {
            return;
        }

        PreviewGpuSurface? surface = null;
        try
        {
            surface = await EnsureSceneGpuSurfaceAsync(ShaderPreviewBackendKind.Direct3D11).ConfigureAwait(true);
            if (coordinator.State.IsSuspendedForHiddenTab
                || !IsExecutionTokenCurrentForActiveContext(capturedToken)
                || !coordinator.IsPresentGenerationCurrent(generation)
                || presentSeq != coordinator.State.LatestD3D11PresentSeq)
            {
                return;
            }

            if (rendererAdapterLuid is not > 0
                || surface.AdapterLuid is not > 0
                || rendererAdapterLuid.Value != surface.AdapterLuid.Value)
            {
                throw new InvalidOperationException(
                    rendererAdapterLuid is > 0 && surface.AdapterLuid is > 0
                        ? $"The Direct3D 11 preview adapter does not match the compositor adapter (renderer 0x{rendererAdapterLuid.Value:X16}, compositor 0x{surface.AdapterLuid.Value:X16})."
                        : "The Direct3D 11 preview adapter or compositor adapter LUID is unavailable.");
            }

            bool presented = await surface.PresentSharedHandleAsync(
                frame.SharedPresentHandle,
                frame.Width, frame.Height,
                frame.PresentSlotIndex,
                isCurrent: () => coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestD3D11PresentSeq, frame.Width, frame.Height),
                isSuperseded: () => presentSeq != coordinator.State.LatestD3D11PresentSeq, composition: frame.D3D12Composition).ConfigureAwait(true);
            if (presented && coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestD3D11PresentSeq, frame.Width, frame.Height))
            {
                coordinator.ConfirmNativePresentation(generation, presentSeq);
                if (!host.IsVisible) host.IsVisible = true;
                SyncSceneOverlayHostVisibility(allowOverlay: true);
            }
        }
        catch (PreviewGpuSurface.PreviewPresentDeferredTimeoutException ex)
        {
            if (coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestD3D11PresentSeq, frame.Width, frame.Height))
                coordinator.ReportTransientPresentTimeout(generation, presentSeq, ex.InFlightOperation, ex);
        }
        catch (Exception ex)
        {
            if (!coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestD3D11PresentSeq, frame.Width, frame.Height)) return;
            coordinator.ReportPresentationFailure(ex, "d3d11-present", ex.Message, $"Direct3D 11 scene present failed: {ex.Message}", generation, presentSeq);
            GLPreviewControl?.NativeScenePresentationActive = false;
            GLPreviewControl?.InvalidateSceneOverlay();
            host.IsVisible = false;
            if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
            if (surface != null) await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
        }
    }

    private async Task PresentSceneVulkanFrameAsync(
        VulkanZeroCopyFramePacket packet,
        Scene3DShaderViewWorker worker,
        int generation,
        long presentSeq)
    {
        var host = SceneGpuPreviewHost;
        var coordinator = _sceneRenderingCoordinator;
        var capturedToken = CaptureCurrentExecutionToken();
        if (host == null
            || coordinator == null
            || coordinator.State.IsSuspendedForHiddenTab
            || !coordinator.IsPresentGenerationCurrent(generation)
            || presentSeq != coordinator.State.LatestVulkanPresentSeq)
        {
            SceneRenderingCoordinator.DiscardVulkanFrame(worker, packet);
            return;
        }

        PreviewGpuSurface? surface = null;
        bool packetHandled = false;
        try
        {
            surface = await EnsureSceneGpuSurfaceAsync(ShaderPreviewBackendKind.Vulkan).ConfigureAwait(true);
            if (coordinator.State.IsSuspendedForHiddenTab
                || !IsExecutionTokenCurrentForActiveContext(capturedToken)
                || !coordinator.IsPresentGenerationCurrent(generation)
                || presentSeq != coordinator.State.LatestVulkanPresentSeq)
            {
                SceneRenderingCoordinator.DiscardVulkanFrame(worker, packet);
                return;
            }
            bool presented = await surface.Vulkan.PresentAsync(
                packet,
                frame => worker.TryExportVulkanPresentSlotAsync(frame),
                (frame, signaled) =>
                {
                    packetHandled = true;
                    if (signaled)
                        SceneRenderingCoordinator.NotifyVulkanPresentConsumerCompletedSafe(worker, frame, consumerSignaledExternalSemaphore: true);
                    else
                        SceneRenderingCoordinator.DiscardVulkanFrame(worker, frame);
                    return Task.CompletedTask;
                },
                isCurrent: () => coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestVulkanPresentSeq, packet.Width, packet.Height),
                isSuperseded: () => presentSeq != coordinator.State.LatestVulkanPresentSeq)
                .ConfigureAwait(true);
            if (presented && coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestVulkanPresentSeq, packet.Width, packet.Height))
            {
                coordinator.ConfirmNativePresentation(generation, presentSeq);
                if (!host.IsVisible) host.IsVisible = true;
                SyncSceneOverlayHostVisibility(allowOverlay: true);
            }
        }
        catch (VulkanCompositionSurface.VulkanPresentDeferredTimeoutException ex)
        {
            if (!coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestVulkanPresentSeq, packet.Width, packet.Height)) return;
            coordinator.ReportPresentationFailure(ex, "vulkan-present-timeout", "deferred-timeout", $"Vulkan scene present timed out; deferring retirement: {ex.Message}", generation, presentSeq);
        }
        catch (Exception ex)
        {
            if (!packetHandled) SceneRenderingCoordinator.DiscardVulkanFrame(worker, packet);
            if (!coordinator.IsNativeFrameCurrent(generation, presentSeq, coordinator.State.LatestVulkanPresentSeq, packet.Width, packet.Height)) return;
            coordinator.ReportPresentationFailure(ex, "vulkan-present", ex.Message, $"Vulkan scene present failed: {ex.Message}", generation, presentSeq);
            GLPreviewControl?.NativeScenePresentationActive = false;
            GLPreviewControl?.InvalidateSceneOverlay();
            host.IsVisible = false;
            if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
            if (surface != null) await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
        }
    }

    private Task ResetSceneGpuSurfaceAsync(PreviewGpuSurface? expectedSurface = null)
    {
        if (expectedSurface != null && !ReferenceEquals(_sceneSurfaces.Current, expectedSurface))
            return Task.CompletedTask;
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        return _sceneSurfaces.RetireAsync(expectedSurface);
    }

    private Task<PreviewGpuSurface> GetNativeMeshSurfaceAsync()
    {
        var backend = ShaderPreviewRendererFactory.Default.PreferredBackend
            ?? throw new PlatformNotSupportedException("No graphics backend is available.");
        return EnsureSceneGpuSurfaceAsync(backend);
    }

    private static DispatcherPriority MapDispatchPriority(Scene3DUiDispatchPriority priority) => priority switch
    {
        Scene3DUiDispatchPriority.Render => DispatcherPriority.Render,
        Scene3DUiDispatchPriority.Background => DispatcherPriority.Background,
        Scene3DUiDispatchPriority.Input => DispatcherPriority.Input,
        _ => Scene3DShaderWaveCompletionPriority
    };

    bool ISceneRenderingHost.IsClosingOrClosed => IsWindowClosingOrClosed;
    bool ISceneRenderingHost.IsWindowMinimized => WindowState == WindowState.Minimized;
    bool ISceneRenderingHost.IsRenderingPaused => !IsVisible || (GLPreviewControl?.IsScene3DRenderingPaused ?? true);
    bool ISceneRenderingHost.IsViewportAvailable => GLPreviewControl != null;
    bool ISceneRenderingHost.IsSceneModeActive => ViewModel.Scene3DPreview.IsSceneModeActive;
    bool ISceneRenderingHost.IsShaderViewEnabled => ViewModel.Scene3DPreview.IsShaderViewEnabled;
    bool ISceneRenderingHost.IsShaderViewAvailable => ViewModel.Scene3DPreview.IsShaderViewAvailable;
    bool ISceneRenderingHost.IsMeshDebugModeActive => ViewModel.Scene3DPreview.IsMeshDebugModeActive;
    bool ISceneRenderingHost.ShowInactiveObjects => ViewModel.Scene3DPreview.ShowInactiveObjects;
    bool ISceneRenderingHost.Uses2DRenderer => ViewModel.Scene3DPreview.Uses2DRenderer;
    bool ISceneRenderingHost.EnableShadows => ViewModel.Scene3DPreview.EnableShadows;
    bool ISceneRenderingHost.EnableSkybox => ViewModel.Scene3DPreview.EnableSkybox;
    bool ISceneRenderingHost.EnableSceneFog => ViewModel.Scene3DPreview.EnableSceneFog;
    bool ISceneRenderingHost.IsWalkModeActive => GLPreviewControl?.IsWalkModeActive == true;
    bool ISceneRenderingHost.IsAssetStreamingActive => IsScene3DAssetStreamingActive;
    bool ISceneRenderingHost.IsMeshStreamingActive => IsScene3DMeshStreamingActive;
    bool ISceneRenderingHost.NativeScenePresentationActive
    {
        get => GLPreviewControl?.NativeScenePresentationActive == true;
        set { if (GLPreviewControl != null) GLPreviewControl.NativeScenePresentationActive = value; }
    }
    bool ISceneRenderingHost.IsGpuPreviewHostVisible
    {
        get => SceneGpuPreviewHost?.IsVisible == true;
        set { if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = value; }
    }
    Scene3DPreviewSnapshot? ISceneRenderingHost.CurrentSnapshot => ViewModel.Scene3DPreview.CurrentSnapshot;
    AssetsManager ISceneRenderingHost.AssetsManager => assetsManager;
    OpenGlOffscreenContext.Viewport? ISceneRenderingHost.SharedOpenGlViewport => GLPreviewControl?.SharedOpenGlViewport;
    bool ISceneRenderingHost.SupportsZeroCopyD3D11Interop => GLPreviewControl?.SupportsZeroCopyD3D11Interop == true;
    long? ISceneRenderingHost.PreferredD3D11AdapterLuid => GLPreviewControl?.PreferredD3D11AdapterLuid;

    Scene3DDisplayMode ISceneRenderingHost.GetActiveDisplayMode() => GetActiveScene3DDisplayMode();
    bool ISceneRenderingHost.IsCompositeAllowed(Scene3DDisplayMode mode) => MeshPreviewControl.IsSceneShaderCompositeAllowed(mode);
    long ISceneRenderingHost.GetDirtyVersion() => GLPreviewControl?.SceneShaderDirtyVersion ?? 0;
    (int Width, int Height) ISceneRenderingHost.GetPendingTargetPixelSize()
    {
        double renderScale = GLPreviewControl != null ? (TopLevel.GetTopLevel(GLPreviewControl)?.RenderScaling ?? 1.0) : 1.0;
        return MeshPreviewControl.ComputeSceneShaderTargetSize(
            GLPreviewControl?.Bounds.Width ?? 0.0,
            GLPreviewControl?.Bounds.Height ?? 0.0,
            renderScale,
            isInteractiveQuality: false,
            maxTextureDimension: GLPreviewControl?.MaxGpuTextureDimension2D ?? 0);
    }
    Scene3DShaderViewRequest? ISceneRenderingHost.CaptureViewRequest() => GLPreviewControl?.CaptureScene3DShaderViewRequest();
    bool ISceneRenderingHost.ShouldRetainCpuOccluderMeshes() => GLPreviewControl?.ShouldRetainCpuOccluderMeshes() ?? false;
    bool ISceneRenderingHost.IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => GLPreviewControl?.IsRequestedVulkanSize(packet) == true;
    bool ISceneRenderingHost.IsProjectScanComplete() => currentScanResult != null && !isBuildingAssetStructures && !isBuildingLazyConnections;
    string? ISceneRenderingHost.ActiveSceneSourcePath => ViewModel.Scene3DPreview.ActiveSourcePath;
    string? ISceneRenderingHost.ResolveDiskPath(string serializedFileName) => SceneRenderingCoordinator.ResolveDiskPathForActiveScene(assetsManager, serializedFileName, ViewModel.Scene3DPreview.ActiveSourcePath, ResolveSceneDependencyDiskPath);
    void ISceneRenderingHost.PostToUi(Action action, Scene3DUiDispatchPriority priority) => Dispatcher.UIThread.Post(action, MapDispatchPriority(priority));
    void ISceneRenderingHost.StartFrameLoop() => StartScene3DShaderFrameLoop();
    void ISceneRenderingHost.EnsureFrameLoopRunning() => EnsureScene3DShaderFrameLoopRunning();
    void ISceneRenderingHost.StopFrameLoop() => StopScene3DShaderFrameLoop();
    bool ISceneRenderingHost.IsContinuousNavigationActive => GLPreviewControl?.IsContinuousNavigationActive == true;
    int ISceneRenderingHost.GetNavigationFrameDelayMs() => GLPreviewControl?.GetNavigationFrameDelayMs() ?? -1;
    void ISceneRenderingHost.ScheduleDeferredPresentRetry(int generation, int delayMs) => ScheduleDeferredPresentRetry(generation, delayMs);
    void ISceneRenderingHost.CancelDeferredPresentRetry() => CancelDeferredPresentRetry();
    void ISceneRenderingHost.SetShaderFrame(Scene3DShaderFrame? frame, Matrix4x4? renderedViewProj)
    {
        if (renderedViewProj.HasValue) GLPreviewControl?.SetScene3DShaderFrame(frame, renderedViewProj);
        else GLPreviewControl?.SetScene3DShaderFrame(frame);
    }
    Scene3DShaderFrame? ISceneRenderingHost.CaptureViewportSnapshot() => GLPreviewControl?.CaptureViewportSnapshot();
    bool ISceneRenderingHost.CanRetainViewportPixels => GLPreviewControl?.CanRetainViewportPixels == true;
    Task ISceneRenderingHost.PrepareGraphicsChangeAsync(Scene3DShaderViewWorker? worker, CancellationToken token) => _sceneSurfaces.PrepareGraphicsChangeAsync(GLPreviewControl, worker, token);
    void ISceneRenderingHost.SetOverlayHostVisible(bool visible) { if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = visible; }
    void ISceneRenderingHost.SyncOverlayHostVisibility(bool allowOverlay, bool invalidate) => SyncSceneOverlayHostVisibility(allowOverlay, invalidate);
    void ISceneRenderingHost.ClearVulkanZeroCopyCallbacks() => GLPreviewControl?.ClearVulkanZeroCopyCallbacks();
    void ISceneRenderingHost.SetGpuHiZActive(bool active) => GLPreviewControl?.SetSceneShaderGpuHiZActive(active);
    void ISceneRenderingHost.NotifyShaderOptionsChanged() => GLPreviewControl?.NotifySceneShaderOptionsChanged();
    void ISceneRenderingHost.RequestDeferredGlFallbackSyncIfNeeded() => GLPreviewControl?.RequestDeferredGlFallbackSyncIfNeeded();
    void ISceneRenderingHost.SuspendForHiddenTab() => GLPreviewControl?.SuspendScene3DForHiddenTab();
    void ISceneRenderingHost.ResumeAfterHiddenTab() => GLPreviewControl?.ResumeScene3DAfterHiddenTab();
    void ISceneRenderingHost.SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) =>
        GLPreviewControl?.SetSceneShaderOccluders(snapshot, occluders);
    void ISceneRenderingHost.SetShaderViewStatusText(string text) => ViewModel.Scene3DPreview.ShaderViewStatusText = text;
    bool ISceneRenderingHost.CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) =>
        SceneGpuPreviewHost is { } gpuHost && gpuHost.IsAttachedToVisualTree();
    bool ISceneRenderingHost.IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => IsSceneGpuSurfaceReadyForBackend(backend);
    long? ISceneRenderingHost.GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) =>
        _sceneSurfaces.Current is { AdapterLuid: > 0 } readySurface && readySurface.BackendKind == backend ? readySurface.AdapterLuid : null;
    Task<bool> ISceneRenderingHost.TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => TryPrepareSceneGpuSurfaceAsync(backend);
    void ISceneRenderingHost.InvalidatePendingSurfacePresents() => _sceneSurfaces.Current?.InvalidatePendingPresents();
    Task ISceneRenderingHost.ResetGpuSurfaceImportsAsync() => _sceneSurfaces.ResetImportsAsync();
    Task ISceneRenderingHost.DrainVisibleSurfaceImportsAsync() => _sceneSurfaces.ResetImportsAsync(keepLastFrame: true);
    Task ISceneRenderingHost.ResetGpuSurfaceAsync() => ResetSceneGpuSurfaceAsync();
    Task ISceneRenderingHost.PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) =>
        PresentSceneD3D11FrameAsync(frame, rendererAdapterLuid, generation, presentSeq);
    Task ISceneRenderingHost.PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) =>
        PresentSceneVulkanFrameAsync(packet, worker, generation, presentSeq);
    void ISceneRenderingHost.StreamTexturesForFallbackEdits(
        Scene3DPreviewSnapshot snapshot, Func<bool> shouldCancel, Func<int, bool> textureIndexFilter,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
        Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch,
        CancellationToken cancellationToken) =>
        Scene3D.Textures.StreamSnapshotTexturesToGpu(snapshot, shouldCancel, textureIndexFilter: textureIndexFilter, onTextureBatch: onTextureBatch,
            cancellationToken: cancellationToken, onHighPrecisionTextureBatch: onHighPrecisionTextureBatch, sourceResolutionOnly: true);

    internal static bool ShouldDeferLiveUpdateToArmedRaf(bool rafActive, bool rafScheduled, bool workerRenderBusy) =>
        SceneRenderingCoordinator.ShouldDeferLiveUpdateToArmedRaf(rafActive, rafScheduled, workerRenderBusy);
    internal static bool IsSpriteFallbackRenderItem(Scene3DRenderItem item) =>
        SceneMaterialVariants.IsSpriteFallbackRenderItem(item);
    internal static bool CanRecycleScene3DShaderWorker(
        bool hasWorker, bool workerExited, bool deviceFailed, ShaderPreviewBackendKind? workerBackendKind,
        ShaderPreviewBackendKind? preferredBackend, bool workerOpenGlViewportMatches, bool workerUsesVulkanZeroCopy,
        bool workerCreatedWithSharedPresent, bool desiredEnableSharedPresent, long? workerAdapterLuid, long? desiredAdapterLuid) =>
        SceneRenderingCoordinator.CanRecycleWorker(
            hasWorker, workerExited, deviceFailed, workerBackendKind, preferredBackend, workerOpenGlViewportMatches,
            workerUsesVulkanZeroCopy, workerCreatedWithSharedPresent, desiredEnableSharedPresent, workerAdapterLuid, desiredAdapterLuid);
    internal static bool TryArmScene3DShaderRafGeneration(bool rafActive, long currentGeneration, ref long scheduledGeneration) =>
        SceneRenderingCoordinator.TryArmRafGeneration(rafActive, currentGeneration, ref scheduledGeneration);
    internal static bool TryConsumeScene3DShaderRafCallback(bool rafActive, long callbackGeneration, long currentGeneration, ref long scheduledGeneration) =>
        SceneRenderingCoordinator.TryConsumeRafCallback(rafActive, callbackGeneration, currentGeneration, ref scheduledGeneration);
    internal static PreparedScene3DShaderMesh BuildPrepackedFromPayload(Scene3DMeshGeometryPayload payload) =>
        SceneMeshPacking.BuildPrepackedFromPayload(payload);
    internal static int ComputeScene3DShaderRenderSignature(Scene3DShaderViewRequest request, Scene3DDisplayMode displayMode, IReadOnlyList<Scene3DShaderDraw> draws) =>
        SceneFrameBuilder.ComputeRenderSignature(request, displayMode, draws);
    internal static int ComputeScene3DShaderRenderSignature(Scene3DShaderViewRequest request, Scene3DDisplayMode displayMode, IReadOnlyList<Scene3DShaderDraw> draws, Scene3DShaderRenderOptions renderOptions) =>
        SceneFrameBuilder.ComputeRenderSignature(request, displayMode, draws, renderOptions);
    internal static HashSet<int> CollectReferencedLightmapIndices(Scene3DPreviewSnapshot snapshot, bool includeInactive) =>
        SceneLightmapPlanner.CollectReferencedLightmapIndices(snapshot, includeInactive);
    internal static Scene3DReflectionProbeGpuEntry ConvertReflectionProbeToGpuEntry(
        Scene3DReflectionProbeInfo probe, ShaderPreviewTexture cubemap, TextureFormat sourceFormat, out Scene3DReflectionProbeBounds bounds) =>
        SceneReflectionProbes.ConvertReflectionProbeToGpuEntry(probe, cubemap, sourceFormat, out bounds);
    internal static bool HasHdrpVolumeSky(Scene3DEnvironmentInfo? environment) =>
        Scene3DEnvironmentCoordinator.HasHdrpVolumeSky(environment);
    internal static int SelectReflectionProbeIndex(Vector3 worldCenterUnity, IReadOnlyList<Scene3DReflectionProbeBounds>? probes, bool useProbeRotation = false) =>
        SceneReflectionProbes.SelectReflectionProbeIndex(worldCenterUnity, probes, useProbeRotation);
    internal static Scene3DDualReflectionProbeSelection SelectDualReflectionProbes(Vector3 worldCenterUnity, IReadOnlyList<Scene3DReflectionProbeBounds>? probes, bool useProbeRotation = false) =>
        SceneReflectionProbes.SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialData(
        Scene3DRenderItem item, MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides) =>
        ScenePbrMaterials.BuildFallbackPbrMaterialData(item, liveOverride, textureMeta, sessionTextureOverrides);
    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialDataForTest(
        Scene3DRenderItem item, MaterialLivePreviewOverride? liveOverride = null,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides = null,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta = null) =>
        ScenePbrMaterials.BuildFallbackPbrMaterialDataForTest(item, liveOverride, sessionTextureOverrides, textureMeta);
    internal static ShaderPreviewTexture CreateBottomUpShaderPreviewTexture(
        byte[] topDownRgba, int width, int height, bool srgb, string assetCacheKey) =>
        ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(topDownRgba, width, height, srgb, assetCacheKey);
    internal static bool AreShadowsSupportedForEnvironment(Scene3DEnvironmentInfo? environment) =>
        Scene3DEnvironmentCoordinator.AreShadowsSupportedForEnvironment(environment);
    internal static bool ShouldSkipHeightFogItem(Scene3DEnvironmentInfo? environment, Scene3DRenderItem item, bool enableFog, out Scene3DHeightFog? heightFog) =>
        Scene3DEnvironmentCoordinator.ShouldSkipHeightFogItem(environment, item, enableFog, out heightFog);
    internal static string FormatScene3DShaderStatusText(
        int realReadyMaterialCount, int fallbackMaterialCount, bool loadingMore, bool shadowsEnabled,
        bool hasSkybox, bool skyboxEnabled, int realReadyUniqueMaterialCount = -1, int unavailableMaterialCount = 0) =>
        Scene3DEnvironmentCoordinator.FormatStatusText(
            realReadyMaterialCount, fallbackMaterialCount, loadingMore, shadowsEnabled,
            hasSkybox, skyboxEnabled, realReadyUniqueMaterialCount, unavailableMaterialCount);
}
