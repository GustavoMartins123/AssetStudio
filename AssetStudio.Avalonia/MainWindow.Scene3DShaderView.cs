#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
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

    private SceneRenderingCoordinator? _sceneRenderingCoordinator;
    private PreviewGpuSurface? _sceneGpuSurface;
    private Task? _sceneGpuSurfaceInitialization;
    private ShaderPreviewBackendKind? _sceneGpuSurfaceBackend;
    private DispatcherTimer? _scene3DShaderTimer;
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
        ViewModel.Scene3DPreview.ShaderViewToggled += enabled => SceneRendering.OnShaderViewToggled(enabled);
        ViewModel.Scene3DPreview.ShaderViewSceneResetRequested += () => SceneRendering.OnSceneResetRequested();
        ViewModel.Scene3DPreview.ShaderOptionsChanged += () => SceneRendering.OnOptionsChanged();
        ViewModel.Scene3DPreview.MeshDebugModeChanged += _ => SceneRendering.OnOptionsChanged();
        ViewModel.Scene3DPreview.WalkModeChanged += enabled =>
        {
            GLPreviewControl?.SyncScene3DSettingsFromViewModel();
            if (ViewModel.Scene3DPreview.IsShaderViewEnabled)
            {
                SceneRendering.OnOptionsChanged();
            }
            if (enabled)
            {
                Dispatcher.UIThread.Post(() => GLPreviewControl?.Focus(), DispatcherPriority.Input);
            }
        };
        ViewModel.Scene3DPreview.WalkSettingsChanged += () =>
        {
            if (ViewModel.Scene3DPreview.IsWalkModeEnabled)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ViewModel.Scene3DPreview.IsWalkModeEnabled)
                    {
                        GLPreviewControl?.Focus();
                    }
                }, DispatcherPriority.Input);
            }
        };
        EnsureScene3DShaderGlHooksAttached();

        if (ViewModel.Scene3DPreview.IsSceneModeActive && ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            StartScene3DShaderView();
        }
    }

    private void EnsureScene3DShaderGlHooksAttached()
    {
        if (_scene3DShaderGlHooksAttached || GLPreviewControl == null)
        {
            return;
        }

        _scene3DShaderGlHooksAttached = true;
        GLPreviewControl.SceneShaderLiveUpdateRequested += () => SceneRendering.OnLiveUpdateRequested();
        GLPreviewControl.Scene3DMeshBatchReceived += OnScene3DShaderStreamedMeshBatch;
        GLPreviewControl.Scene3DGlFallbackSyncRequested += OnScene3DGlFallbackSyncRequested;
        GLPreviewControl.Scene3DGpuPickAsync = PickScene3DItemOnGpuAsync;
        GLPreviewControl.Scene3DResolveTerrainData = (sf, pid) => SceneRendering.ResolveTerrainDataEphemeral(sf, pid);
        GLPreviewControl.Scene3DResolveMeshForDebug = unique => SceneRendering.ResolveMeshForDebugEphemeral(unique);
    }

    private async Task<MeshPreviewControl.Scene3DGpuPickOutcome?> PickScene3DItemOnGpuAsync(
        MeshPreviewControl.Scene3DGpuPickRequest request,
        CancellationToken cancellationToken)
    {
        var dto = new Scene3DGpuPickRequestData(
            request.Snapshot, request.Candidates, request.ClickX, request.ClickY,
            request.ViewportWidth, request.ViewportHeight, request.ViewRightHanded,
            request.ProjectionOpenGl, request.EyeRightHanded, request.NearPlane,
            request.FarPlane, request.Uses2DRenderer);
        var result = await SceneRendering.PickItemOnGpuAsync(dto, cancellationToken).ConfigureAwait(false);
        return result == null
            ? null
            : new MeshPreviewControl.Scene3DGpuPickOutcome(result.Hit, result.UsedGpuPick, result.UnresolvedCandidateIndices);
    }

    private void PauseScene3DShaderViewForSceneTransition() => SceneRendering.PauseForSceneTransition();
    private void BeginScene3DShaderViewSceneTransition() => SceneRendering.BeginSceneTransition();
    private void EndScene3DShaderViewSceneTransition() => SceneRendering.EndSceneTransition();
    private void ResumeScene3DShaderViewAfterAbortedTransition() => SceneRendering.ResumeAfterAbortedTransition();

    private void StartScene3DShaderView()
    {
        EnsureScene3DShaderGlHooksAttached();
        SceneRendering.Start();
    }

    private void StopScene3DShaderView(bool synchronousDispose = false)
    {
        if (_sceneRenderingCoordinator == null)
        {
            return;
        }

        _sceneRenderingCoordinator.Stop(synchronousDispose);
        if (synchronousDispose)
        {
            _sceneRenderingCoordinator.Dispose();
            _sceneRenderingCoordinator = null;
        }
    }

    private void TickScene3DShaderView() => _sceneRenderingCoordinator?.Tick();
    private void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot) => _sceneRenderingCoordinator?.OnMeshStreamingCompleted(snapshot);

    internal void OnScene3DShaderStreamedMeshBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch) =>
        SceneRendering.OnStreamedMeshBatch(snapshot, batch);

    private void StartScene3DShaderFrameLoop()
    {
        var state = SceneRendering.State;
        if (state.IsSuspendedForHiddenTab || IsWindowClosingOrClosed)
        {
            return;
        }

        state.ActiveExecutionToken = CaptureCurrentExecutionToken(includeActiveTab: false);
        state.RafActive = true;
        state.RafGeneration++;
        ScheduleNextScene3DShaderFrame();
    }

    private void EnsureScene3DShaderFrameLoopRunning()
    {
        if (SceneRendering.State.IsSuspendedForHiddenTab || IsWindowClosingOrClosed)
        {
            return;
        }

        if (!SceneRendering.State.RafActive)
        {
            StartScene3DShaderFrameLoop();
            return;
        }

        ScheduleNextScene3DShaderFrame();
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
    }

    private void ScheduleNextScene3DShaderFrame()
    {
        var state = SceneRendering.State;
        if (!state.RafActive || state.IsSuspendedForHiddenTab || IsWindowClosingOrClosed)
        {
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
                topLevel.RequestAnimationFrame(_ => OnScene3DShaderAnimationFrame(generation));
            }
            return;
        }

        _scene3DShaderTimer ??= CreateScene3DShaderTimer();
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
        _sceneRenderingCoordinator.Tick();

        if (state.RafActive && !state.IsSuspendedForHiddenTab && generation == state.RafGeneration)
        {
            ScheduleNextScene3DShaderFrame();
        }
    }

    private DispatcherTimer CreateScene3DShaderTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DShaderViewIntervalMs) };
        timer.Tick += (_, _) =>
        {
            if (IsWindowClosingOrClosed || _sceneRenderingCoordinator?.State.IsSuspendedForHiddenTab == true)
            {
                timer.Stop();
                return;
            }

            if (TopLevel.GetTopLevel(this) != null)
            {
                timer.Stop();
                EnsureScene3DShaderFrameLoopRunning();
                GLPreviewControl?.StepActiveNavigationFrameFromHost();
                TickScene3DShaderView();
                return;
            }

            GLPreviewControl?.StepActiveNavigationFrameFromHost();
            TickScene3DShaderView();
        };
        return timer;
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
        _sceneGpuSurface is { Ready: true } surface
        && surface.BackendKind == backend
        && _sceneGpuSurfaceBackend == backend
        && _sceneGpuSurfaceInitialization is { IsCompletedSuccessfully: true };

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

    private async Task<PreviewGpuSurface> EnsureSceneGpuSurfaceAsync(ShaderPreviewBackendKind backend)
    {
        var host = SceneGpuPreviewHost;
        if (host == null)
            throw new InvalidOperationException("Native preview host is unavailable.");

        var surface = _sceneGpuSurface;
        var initialization = _sceneGpuSurfaceInitialization;
        bool needsReset = surface != null
            && (_sceneGpuSurfaceBackend != backend
                || initialization is { IsFaulted: true } or { IsCanceled: true }
                || (initialization is { IsCompletedSuccessfully: true } && !surface.Ready));
        if (needsReset)
        {
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
            surface = null;
            initialization = null;
        }

        surface = _sceneGpuSurface;
        if (surface == null)
        {
            surface = new PreviewGpuSurface(host);
            _sceneGpuSurface = surface;
            _sceneGpuSurfaceBackend = backend;
            initialization = surface.InitializeAsync(backend);
            _sceneGpuSurfaceInitialization = initialization;
        }
        else if (initialization == null)
        {
            initialization = surface.InitializeAsync(backend);
            _sceneGpuSurfaceInitialization = initialization;
        }

        try
        {
            await initialization.ConfigureAwait(true);
            if (!ReferenceEquals(_sceneGpuSurface, surface) || !surface.Ready)
                throw new InvalidOperationException("The native preview surface was reset during initialization.");
            return surface;
        }
        catch
        {
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
            throw;
        }
    }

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
                frame.Width,
                frame.Height,
                frame.PresentSlotIndex >= 0 ? frame.PresentSlotIndex : 0,
                isCurrent: () => coordinator.IsPresentGenerationCurrent(generation),
                isSuperseded: () => presentSeq != coordinator.State.LatestD3D11PresentSeq).ConfigureAwait(true);
            if (presented && coordinator.IsPresentGenerationCurrent(generation))
            {
                coordinator.State.PresentedGeneration = generation;
                if (!host.IsVisible) host.IsVisible = true;
                surface.Resize();
                SyncSceneOverlayHostVisibility(allowOverlay: true);
                coordinator.WakeDeferredPresentRetryIfNeeded(generation);
            }
        }
        catch (Exception ex)
        {
            if (!coordinator.IsPresentGenerationCurrent(generation)) return;
            coordinator.LogWarningOnce("d3d11-present", ex.Message, $"Direct3D 11 scene present failed: {ex.Message}");
            GLPreviewControl?.NativeScenePresentationActive = false;
            GLPreviewControl?.InvalidateSceneOverlay();
            host.IsVisible = false;
            if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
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
                isCurrent: () => coordinator.IsPresentGenerationCurrent(generation),
                isSuperseded: () => presentSeq != coordinator.State.LatestVulkanPresentSeq)
                .ConfigureAwait(true);
            if (presented && coordinator.IsPresentGenerationCurrent(generation))
            {
                coordinator.State.PresentedGeneration = generation;
                if (!host.IsVisible) host.IsVisible = true;
                surface.Resize();
                SyncSceneOverlayHostVisibility(allowOverlay: true);
                coordinator.WakeDeferredPresentRetryIfNeeded(generation);
            }
        }
        catch (Exception ex)
        {
            if (!packetHandled) SceneRenderingCoordinator.DiscardVulkanFrame(worker, packet);
            if (!coordinator.IsPresentGenerationCurrent(generation)) return;
            coordinator.LogWarningOnce("vulkan-present", ex.Message, $"Vulkan scene present failed: {ex.Message}");
            GLPreviewControl?.NativeScenePresentationActive = false;
            GLPreviewControl?.InvalidateSceneOverlay();
            host.IsVisible = false;
            if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
        }
    }

    private async Task ResetSceneGpuSurfaceImportsAsync()
    {
        var surface = _sceneGpuSurface;
        if (surface == null) return;
        if (surface.CachedSlotCount == 0)
        {
            surface.SetVisible(false);
            return;
        }
        try
        {
            await surface.ResetAsync().ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ResetSceneGpuSurfaceAsync(PreviewGpuSurface? expectedSurface = null)
    {
        var surface = _sceneGpuSurface;
        if (expectedSurface != null && !ReferenceEquals(surface, expectedSurface)) return;
        _sceneGpuSurface = null;
        _sceneGpuSurfaceInitialization = null;
        _sceneGpuSurfaceBackend = null;
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (surface != null)
        {
            await surface.DisposeAsync().ConfigureAwait(true);
        }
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
    bool ISceneRenderingHost.IsRenderingPaused => GLPreviewControl?.IsScene3DRenderingPaused ?? true;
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
            isInteractiveQuality: false);
    }
    Scene3DShaderViewRequest? ISceneRenderingHost.CaptureViewRequest() => GLPreviewControl?.CaptureScene3DShaderViewRequest();
    bool ISceneRenderingHost.ShouldRetainCpuOccluderMeshes() => GLPreviewControl?.ShouldRetainCpuOccluderMeshes() ?? false;
    bool ISceneRenderingHost.IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => GLPreviewControl?.IsRequestedVulkanSize(packet) == true;
    bool ISceneRenderingHost.IsProjectScanComplete() => currentScanResult != null && !isBuildingAssetStructures && !isBuildingLazyConnections;
    string? ISceneRenderingHost.ResolveDiskPath(string serializedFileName) => ResolveSceneDependencyDiskPath(serializedFileName);
    void ISceneRenderingHost.PostToUi(Action action, Scene3DUiDispatchPriority priority) => Dispatcher.UIThread.Post(action, MapDispatchPriority(priority));
    void ISceneRenderingHost.StartFrameLoop() => StartScene3DShaderFrameLoop();
    void ISceneRenderingHost.EnsureFrameLoopRunning() => EnsureScene3DShaderFrameLoopRunning();
    void ISceneRenderingHost.StopFrameLoop() => StopScene3DShaderFrameLoop();
    void ISceneRenderingHost.SetShaderFrame(Scene3DShaderFrame? frame, Matrix4x4? renderedViewProj)
    {
        if (renderedViewProj.HasValue)
            GLPreviewControl?.SetScene3DShaderFrame(frame, renderedViewProj);
        else
            GLPreviewControl?.SetScene3DShaderFrame(frame);
    }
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
        _sceneGpuSurface is { AdapterLuid: > 0 } readySurface && readySurface.BackendKind == backend ? readySurface.AdapterLuid : null;
    Task<bool> ISceneRenderingHost.TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => TryPrepareSceneGpuSurfaceAsync(backend);
    void ISceneRenderingHost.InvalidatePendingSurfacePresents() => _sceneGpuSurface?.InvalidatePendingPresents();
    Task ISceneRenderingHost.ResetGpuSurfaceImportsAsync() => ResetSceneGpuSurfaceImportsAsync();
    Task ISceneRenderingHost.ResetGpuSurfaceAsync() => ResetSceneGpuSurfaceAsync();
    Task ISceneRenderingHost.PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) =>
        PresentSceneD3D11FrameAsync(frame, rendererAdapterLuid, generation, presentSeq);
    Task ISceneRenderingHost.PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) =>
        PresentSceneVulkanFrameAsync(packet, worker, generation, presentSeq);
    void ISceneRenderingHost.StreamTexturesForFallbackEdits(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Func<int, bool> textureIndexFilter,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
        CancellationToken cancellationToken) =>
        StreamSnapshotTexturesToGpu(snapshot, shouldCancel, textureIndexFilter: textureIndexFilter, onTextureBatch: onTextureBatch, cancellationToken: cancellationToken);

    internal static int ResolveScene3DShaderPrepConcurrency(bool isAssetStreamingActive, int processorCount) =>
        Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive, processorCount);
    internal static bool ShouldDeferLiveUpdateToArmedRaf(bool rafActive, bool rafScheduled, bool workerRenderBusy) =>
        SceneRenderingCoordinator.ShouldDeferLiveUpdateToArmedRaf(rafActive, rafScheduled, workerRenderBusy);
    internal static bool IsSpriteFallbackRenderItem(Scene3DRenderItem item) =>
        SceneRenderingCoordinator.IsSpriteFallbackRenderItem(item);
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
        SceneRenderingCoordinator.BuildPrepackedFromPayload(payload);
    internal static int ComputeScene3DShaderRenderSignature(Scene3DShaderViewRequest request, Scene3DDisplayMode displayMode, IReadOnlyList<Scene3DShaderDraw> draws) =>
        SceneRenderingCoordinator.ComputeRenderSignature(request, displayMode, draws);
    internal static int ComputeScene3DShaderRenderSignature(Scene3DShaderViewRequest request, Scene3DDisplayMode displayMode, IReadOnlyList<Scene3DShaderDraw> draws, Scene3DShaderRenderOptions renderOptions) =>
        SceneRenderingCoordinator.ComputeRenderSignature(request, displayMode, draws, renderOptions);
    internal static HashSet<int> CollectReferencedLightmapIndices(Scene3DPreviewSnapshot snapshot, bool includeInactive) =>
        Scene3DEnvironmentCoordinator.CollectReferencedLightmapIndices(snapshot, includeInactive);
    internal static bool ShouldUpgradeMeshInPrepWave(Scene3DShaderMeshTier currentTier, bool itemHasReadyMaterialRequiringFullMesh, bool isMeshStreamingActive = false) =>
        Scene3DShaderWavePlanner.ShouldUpgradeMeshInPrepWave(currentTier, itemHasReadyMaterialRequiringFullMesh, isMeshStreamingActive);
    internal static bool ShouldDeferDrawForFullMeshUpgrade(int meshKey, int itemMeshIndex, bool materialRequiresFullMesh, Scene3DShaderMeshTier meshTier) =>
        Scene3DShaderWavePlanner.ShouldDeferDrawForFullMeshUpgrade(meshKey, itemMeshIndex, materialRequiresFullMesh, meshTier);
    internal static bool ShouldDeferDrawForPendingLightmap(
        bool isFallbackPbr, int itemLightmapIndex, IReadOnlySet<int> validLightmaps,
        IReadOnlyDictionary<int, Scene3DLightmapEntry> declaredLightmaps, IReadOnlySet<int> failedLightmaps, bool environmentLoadCompleted) =>
        Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(
            isFallbackPbr, itemLightmapIndex, validLightmaps, declaredLightmaps, failedLightmaps, environmentLoadCompleted);
    internal static bool ShouldScheduleScene3DShaderRender(
        bool isStreamingActive, bool isImmediateUserOrCameraInput, bool hasRenderedUnifiedFrame,
        bool workerRenderBusy, double elapsedSinceLastStreamingRenderMs,
        int streamingRedrawIntervalMs = Scene3DShaderViewSessionState.StreamingRedrawIntervalMs) =>
        Scene3DShaderWavePlanner.ShouldScheduleRender(
            isStreamingActive, isImmediateUserOrCameraInput, hasRenderedUnifiedFrame,
            workerRenderBusy, elapsedSinceLastStreamingRenderMs, streamingRedrawIntervalMs);
    internal static List<List<T>> PartitionBundleWorkGroups<T>(IReadOnlyList<List<T>> bundleGroups, int maxParallelTasks, int minSliceSize = 2) =>
        Scene3DShaderWavePlanner.PartitionBundleWorkGroups(bundleGroups, maxParallelTasks, minSliceSize);
    internal static T[] FlattenBundleWorkGroups<T>(IReadOnlyList<List<T>> bundleGroups) =>
        Scene3DShaderWavePlanner.FlattenBundleWorkGroups(bundleGroups);
    internal static IReadOnlyList<Scene3DRenderItem> BuildSceneShaderPreparationOrder(Scene3DPreviewSnapshot snapshot, IReadOnlyList<Scene3DShaderViewItem> initialView, bool includeInactive = true) =>
        Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, initialView, includeInactive);
    internal static Scene3DShaderMaterialMeshIndex BuildSceneShaderMaterialMeshIndex(
        IReadOnlyList<Scene3DRenderItem> orderedItems, int uniqueMeshCount,
        Func<Scene3DRenderItem, (bool HasKey, int MaterialKey)> resolveMaterialKey, Scene3DPreviewSnapshot? snapshot = null) =>
        Scene3DShaderWavePlanner.BuildMaterialMeshIndex(orderedItems, uniqueMeshCount, resolveMaterialKey, snapshot);
    internal static int QueueUrgentFullMeshUpgradesForMaterials(
        IEnumerable<int> materialKeysRequiringFullMesh, Scene3DShaderMaterialMeshIndex? materialMeshIndex,
        IReadOnlyDictionary<int, Scene3DShaderMeshTier> meshTiers, HashSet<int> urgentFullMeshUpgrades, bool includeInactive) =>
        Scene3DShaderWavePlanner.QueueUrgentFullMeshUpgradesForMaterials(
            materialKeysRequiringFullMesh, materialMeshIndex, meshTiers, urgentFullMeshUpgrades, includeInactive);
    internal static Scene3DShaderWaveSelectionResult SelectScene3DShaderPrepWave(
        Scene3DPreviewSnapshot snapshot, IReadOnlyList<Scene3DRenderItem> orderedItems, IReadOnlyList<Scene3DShaderViewItem>? currentVisibleItems,
        int startIndex, bool includeInactive, bool meshStreamingActive, HashSet<int> knownMaterialKeys, HashSet<int> readyMaterialKeys,
        HashSet<int> materialsRequiringFullMesh, IReadOnlyDictionary<int, Scene3DShaderMeshTier> meshTiers, IReadOnlySet<int> urgentFullMeshUpgrades,
        Func<Scene3DRenderItem, (bool HasKey, int MaterialKey, bool IsLightmapped, bool HasDirLightmap, bool HasShadowMask)> resolveMaterialKey,
        Func<int, Scene3DMeshGeometryPayload?> resolveFallbackPayload, int effectiveFogMode, bool uses2DRenderer,
        int materialWaveLimit = Scene3DShaderViewSessionState.PrepWaveLimit, int meshWaveLimit = Scene3DShaderViewSessionState.MeshWaveLimit,
        CancellationToken prepToken = default, Scene3DShaderMaterialMeshIndex? materialMeshIndex = null) =>
        Scene3DShaderWavePlanner.SelectPrepWave(
            snapshot, orderedItems, currentVisibleItems, startIndex, includeInactive, meshStreamingActive,
            knownMaterialKeys, readyMaterialKeys, materialsRequiringFullMesh, meshTiers, urgentFullMeshUpgrades,
            resolveMaterialKey, resolveFallbackPayload, effectiveFogMode, uses2DRenderer,
            materialWaveLimit, meshWaveLimit, prepToken, materialMeshIndex);
    internal static Task RunScene3DShaderPrepWaveWithGuaranteedCompletionAsync(Func<Task> waveWork, Action<bool, Exception?> postCompletion) =>
        Scene3DShaderWavePlanner.RunPrepWaveWithGuaranteedCompletionAsync(waveWork, postCompletion);
    internal static Scene3DReflectionProbeGpuEntry ConvertReflectionProbeToGpuEntry(
        Scene3DReflectionProbeInfo probe, ShaderPreviewTexture cubemap, TextureFormat sourceFormat, out Scene3DReflectionProbeBounds bounds) =>
        Scene3DEnvironmentCoordinator.ConvertReflectionProbeToGpuEntry(probe, cubemap, sourceFormat, out bounds);
    internal static bool HasHdrpVolumeSky(Scene3DEnvironmentInfo? environment) =>
        Scene3DEnvironmentCoordinator.HasHdrpVolumeSky(environment);
    internal static int SelectReflectionProbeIndex(Vector3 worldCenterUnity, IReadOnlyList<Scene3DReflectionProbeBounds>? probes, bool useProbeRotation = false) =>
        Scene3DEnvironmentCoordinator.SelectReflectionProbeIndex(worldCenterUnity, probes, useProbeRotation);
    internal static Scene3DDualReflectionProbeSelection SelectDualReflectionProbes(Vector3 worldCenterUnity, IReadOnlyList<Scene3DReflectionProbeBounds>? probes, bool useProbeRotation = false) =>
        Scene3DEnvironmentCoordinator.SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialData(
        Scene3DRenderItem item, MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides) =>
        Scene3DEnvironmentCoordinator.BuildFallbackPbrMaterialData(item, liveOverride, textureMeta, sessionTextureOverrides);
    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialDataForTest(
        Scene3DRenderItem item, MaterialLivePreviewOverride? liveOverride = null,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides = null,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta = null) =>
        Scene3DEnvironmentCoordinator.BuildFallbackPbrMaterialDataForTest(item, liveOverride, sessionTextureOverrides, textureMeta);
    internal static ShaderPreviewTexture CreateBottomUpShaderPreviewTexture(
        byte[] topDownRgba, int width, int height, bool srgb, string assetCacheKey) =>
        Scene3DEnvironmentCoordinator.CreateBottomUpShaderPreviewTexture(topDownRgba, width, height, srgb, assetCacheKey);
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
