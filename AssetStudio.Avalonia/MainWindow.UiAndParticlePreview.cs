#nullable enable
using System;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private Point _uiCanvasLastPointerPoint;
    private bool _uiCanvasIsPanning;
    private DispatcherTimer? _particlePreviewTimer;
    private Action<TimeSpan>? _cachedParticleRafCallback;
    private long _activeParticleRafGeneration;
    private Point _particleLastPointerPoint;
    private bool _particleIsOrbiting;
    private bool _particleIsPanning;
    private UiAndParticlePreviewCoordinator? _uiAndParticlePreviewCoordinator;

    private UiAndParticlePreviewCoordinator GetUiParticleCoordinator() =>
        Volatile.Read(ref _uiAndParticlePreviewCoordinator)
        ?? (Interlocked.CompareExchange(ref _uiAndParticlePreviewCoordinator, CreateUiParticleCoordinator(), null)
            ?? Volatile.Read(ref _uiAndParticlePreviewCoordinator)!);

    private UiAndParticlePreviewCoordinator CreateUiParticleCoordinator() => new(new UiAndParticlePreviewHost
    {
        GetAssetsManager = () => assetsManager, GetAssemblyLoader = () => assemblyLoader, GetLogger = () => logger,
        GetUnityProjectExporterService = () => _unityProjectExporterService, GetUiCanvasPreview = () => ViewModel.UiCanvasPreview,
        GetParticleSystemPreview = () => ViewModel.ParticleSystemPreview, GetPreviewSession = () => PreviewSession,
        GetSceneHierarchy = () => SceneHierarchy, GetExportState = () => ExportState, GetDialogService = () => ViewModel.DialogService,
        IsClosingOrClosed = () => IsWindowClosingOrClosed, PostToUi = action => Dispatcher.UIThread.Post(action),
        StatusStripUpdate = StatusStripUpdate, PrioritizeUserInteraction = ms => PrioritizeUserInteraction(ms),
        ConfirmLeaveScene3DSessionAsync = ConfirmLeaveScene3DSessionAsync, EnsureAssemblyLoaderReadyAsync = ct => EnsureAssemblyLoaderReadyAsync(ct),
        BeginAsyncPreviewRequest = () => { var token = BeginAsyncPreviewRequest(out var reqId, out var ver); return (token, reqId, ver); },
        IsPreviewRequestCurrent = IsPreviewRequestCurrent, ClearScene3DAndLive2DPreviewState = ClearScene3DAndLive2DPreviewState,
        HideStandardPreviewSurfacesForInteractivePanel = HideStandardPreviewSurfacesForInteractivePanel,
        StartParticleAnimationLoop = StartParticleAnimationLoop, PreviewDefaultDumpAsync = PreviewDefaultDumpAsync,
        ResolveSceneDependencyDiskPath = ResolveSceneDependencyDiskPath, RemovePendingFileFromProgressiveQueue = RemovePendingFileFromProgressiveQueue,
        ResolveScene3DAssetItem = ResolveScene3DAssetItem, ResolveAssetForPreview = ResolveAssetForPreview,
        PickExportFolderDialogAsync = PickExportFolderDialogAsync, SaveExportFolder = SaveExportFolder,
        BeginSceneExportMemoryScope = BeginSceneExportMemoryScope, ReportSceneExportProgress = ReportSceneExportProgress,
        ResolveTextureForModelConverter = (m, p, t) => ResolveTextureForModelConverter(m, p, t),
        CreateSceneExportResolvers = () => { var ctx = new SceneExportResolverContext(); return (r => ResolveSceneMeshForRenderer(r, ctx), (r, m, s) => ResolveSceneMaterialForSubmesh(r, m, s, ctx)); },
        CompleteUnityProjectExportUiAsync = (r, f, l) => CompleteUnityProjectExportUiAsync(r, f, l)
    });

    private bool IsUiOrParticlePreviewActive => ViewModel.UiCanvasPreview.IsActive || ViewModel.ParticleSystemPreview.IsActive;
    private AssetStudio.Object? ResolvePPtrObjectForUiOrParticles(SerializedFile sourceFile, int fileId, long pathId) => GetUiParticleCoordinator().ResolvePPtrObjectForUiOrParticles(sourceFile, fileId, pathId);
    private OrderedDictionary? ReadNativeObjectFieldsWithFallback(AssetStudio.Object obj) => GetUiParticleCoordinator().ReadNativeObjectFieldsWithFallback(obj);
    private OrderedDictionary? ReadMonoBehaviourFieldsSync(MonoBehaviour mb) => GetUiParticleCoordinator().ReadMonoBehaviourFieldsSync(mb);
    internal bool TryStartUiMonoBehaviourPreview(AssetItem assetItem, MonoBehaviour monoBehaviour) => GetUiParticleCoordinator().TryStartUiMonoBehaviourPreview(assetItem, monoBehaviour);
    private void PreviewUiObjectAsync(AssetItem assetItem, AssetStudio.Object asset) => GetUiParticleCoordinator().PreviewUiObjectAsync(assetItem, asset);
    private void PreviewParticleObjectAsync(AssetItem assetItem, AssetStudio.Object asset) => GetUiParticleCoordinator().PreviewParticleObjectAsync(assetItem, asset);
    private void SuspendUiAndParticlePreviewForHiddenTab() => GetUiParticleCoordinator().SuspendForHiddenTab(StopParticleAnimationLoop);
    private void ResumeUiAndParticlePreviewAfterHiddenTab() => GetUiParticleCoordinator().ResumeAfterHiddenTab(RenderUiCanvasPreviewFrame, RenderParticlePreviewFrame);

    private bool _uiAndParticleHooksAttached;

    private void InitializeUiAndParticlePreviewHooks()
    {
        if (_uiAndParticleHooksAttached)
        {
            return;
        }

        _uiAndParticleHooksAttached = true;
        var coordinator = GetUiParticleCoordinator();
        coordinator.AttachViewModelHooks(RenderUiCanvasPreviewFrame, OnUiCanvasPreviewClosed, RenderParticlePreviewFrame, StopParticleAnimationLoop, OnParticlePreviewClosed);
        if (UiCanvasPreviewViewport != null)
        {
            UiCanvasPreviewViewport.PointerPressed += UiCanvasPreviewViewport_PointerPressed;
            UiCanvasPreviewViewport.PointerReleased += UiCanvasPreviewViewport_PointerReleased;
            UiCanvasPreviewViewport.PointerMoved += UiCanvasPreviewViewport_PointerMoved;
            UiCanvasPreviewViewport.PointerWheelChanged += UiCanvasPreviewViewport_PointerWheelChanged;
            UiCanvasPreviewViewport.SizeChanged += UiCanvasPreviewViewport_SizeChanged;
        }
        if (ParticlePreviewViewport != null)
        {
            ParticlePreviewViewport.PointerPressed += ParticlePreviewViewport_PointerPressed;
            ParticlePreviewViewport.PointerReleased += ParticlePreviewViewport_PointerReleased;
            ParticlePreviewViewport.PointerMoved += ParticlePreviewViewport_PointerMoved;
            ParticlePreviewViewport.PointerWheelChanged += ParticlePreviewViewport_PointerWheelChanged;
            ParticlePreviewViewport.SizeChanged += ParticlePreviewViewport_SizeChanged;
        }
        _particlePreviewTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _particlePreviewTimer.Tick -= OnParticlePreviewTimerTick;
        _particlePreviewTimer.Tick += OnParticlePreviewTimerTick;
    }

    private void UnwireUiAndParticlePreviewHooks()
    {
        if (_uiAndParticleHooksAttached)
        {
            _uiAndParticleHooksAttached = false;
            if (UiCanvasPreviewViewport != null)
            {
                UiCanvasPreviewViewport.PointerPressed -= UiCanvasPreviewViewport_PointerPressed;
                UiCanvasPreviewViewport.PointerReleased -= UiCanvasPreviewViewport_PointerReleased;
                UiCanvasPreviewViewport.PointerMoved -= UiCanvasPreviewViewport_PointerMoved;
                UiCanvasPreviewViewport.PointerWheelChanged -= UiCanvasPreviewViewport_PointerWheelChanged;
                UiCanvasPreviewViewport.SizeChanged -= UiCanvasPreviewViewport_SizeChanged;
            }
            if (ParticlePreviewViewport != null)
            {
                ParticlePreviewViewport.PointerPressed -= ParticlePreviewViewport_PointerPressed;
                ParticlePreviewViewport.PointerReleased -= ParticlePreviewViewport_PointerReleased;
                ParticlePreviewViewport.PointerMoved -= ParticlePreviewViewport_PointerMoved;
                ParticlePreviewViewport.PointerWheelChanged -= ParticlePreviewViewport_PointerWheelChanged;
                ParticlePreviewViewport.SizeChanged -= ParticlePreviewViewport_SizeChanged;
            }
        }

        StopAndDetachParticlePreviewTimer();
        Interlocked.Exchange(ref _uiAndParticlePreviewCoordinator, null)?.Dispose();
    }

    private void StopAndDetachParticlePreviewTimer()
    {
        Volatile.Write(ref _activeParticleRafGeneration, 0L);
        if (_particlePreviewTimer != null)
        {
            _particlePreviewTimer.Stop();
            _particlePreviewTimer.Tick -= OnParticlePreviewTimerTick;
            _particlePreviewTimer = null;
        }
    }

    private void OnUiCanvasPreviewClosed()
    {
        UiCanvasPreviewCanvas?.InvalidateVisual();
        PreviewLabel.IsVisible = true;
    }

    private void OnParticlePreviewClosed() => PreviewLabel.IsVisible = true;

    private void UiCanvasPreviewViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_uiCanvasIsPanning) return;
        _uiCanvasIsPanning = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void UiCanvasPreviewViewport_SizeChanged(object? sender, global::Avalonia.Controls.SizeChangedEventArgs e)
    {
        if (CanRenderUiCanvasPreview())
        {
            RenderUiCanvasPreviewFrame();
        }
    }

    private void ParticlePreviewViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_particleIsOrbiting && !_particleIsPanning) return;
        _particleIsOrbiting = _particleIsPanning = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void ParticlePreviewViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!ViewModel.ParticleSystemPreview.IsActive) return;
        ViewModel.ParticleSystemPreview.ZoomDelta((float)e.Delta.Y);
        e.Handled = true;
    }

    private void ParticlePreviewViewport_SizeChanged(object? sender, global::Avalonia.Controls.SizeChangedEventArgs e)
    {
        if (CanRenderParticlePreview())
        {
            RenderParticlePreviewFrame();
        }
    }

    private void OnParticlePreviewTimerTick(object? sender, EventArgs e)
    {
        if (_tabSuspensionCoordinator.IsSuspended
            || WindowState == global::Avalonia.Controls.WindowState.Minimized
            || !IsVisible
            || ParticlePreviewCanvas is { IsEffectivelyVisible: false })
        {
            StopParticleAnimationLoop();
            return;
        }

        _uiAndParticlePreviewCoordinator?.HandleFallbackTimerTick(IsWindowClosingOrClosed, StopParticleAnimationLoop);
    }

    private bool CanRenderUiCanvasPreview() =>
        !IsWindowClosingOrClosed
        && !_tabSuspensionCoordinator.IsSuspended
        && WindowState != global::Avalonia.Controls.WindowState.Minimized
        && IsVisible
        && ViewModel.UiCanvasPreview.IsActive
        && UiCanvasPreviewCanvas is { IsEffectivelyVisible: true };

    private bool CanRenderParticlePreview() =>
        !IsWindowClosingOrClosed
        && !_tabSuspensionCoordinator.IsSuspended
        && WindowState != global::Avalonia.Controls.WindowState.Minimized
        && IsVisible
        && ViewModel.ParticleSystemPreview.IsActive
        && ParticlePreviewCanvas is { IsEffectivelyVisible: true };

    private void StartParticleAnimationLoop()
    {
        if (IsWindowClosingOrClosed
            || _tabSuspensionCoordinator.IsSuspended
            || WindowState == global::Avalonia.Controls.WindowState.Minimized
            || !IsVisible
            || !ViewModel.ParticleSystemPreview.IsActive
            || !ViewModel.ParticleSystemPreview.IsPlaying
            || ParticlePreviewCanvas is { IsEffectivelyVisible: false })
        {
            return;
        }
        var coordinator = GetUiParticleCoordinator();
        if (global::Avalonia.Controls.TopLevel.GetTopLevel(this) is { } topLevel)
        {
            _particlePreviewTimer?.Stop();
            if (coordinator.BeginParticleRafLoop(out var generation))
            {
                Volatile.Write(ref _activeParticleRafGeneration, generation);
                _cachedParticleRafCallback ??= OnParticleAnimationFrame;
                topLevel.RequestAnimationFrame(_cachedParticleRafCallback);
            }
            return;
        }
        coordinator.BeginParticleAnimationLoop(hasVSyncSurface: false);
        _particlePreviewTimer?.Start();
    }

    private void StopParticleAnimationLoop()
    {
        Volatile.Write(ref _activeParticleRafGeneration, 0L);
        GetUiParticleCoordinator().StopParticleAnimationLoop();
        _particlePreviewTimer?.Stop();
    }

    private void OnParticleAnimationFrame(TimeSpan frameTimestamp)
    {
        var generation = Volatile.Read(ref _activeParticleRafGeneration);
        var coordinator = GetUiParticleCoordinator();
        if (generation == 0L
            || IsWindowClosingOrClosed
            || _tabSuspensionCoordinator.IsSuspended
            || WindowState == global::Avalonia.Controls.WindowState.Minimized
            || !IsVisible
            || ParticlePreviewCanvas is { IsEffectivelyVisible: false })
        {
            coordinator.StopParticleRafLoop();
            return;
        }

        if (!coordinator.HandleParticleAnimationFrame(generation, frameTimestamp, IsWindowClosingOrClosed)) return;
        if (Volatile.Read(ref _activeParticleRafGeneration) == generation
            && global::Avalonia.Controls.TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(_cachedParticleRafCallback ??= OnParticleAnimationFrame);
        }
        else
        {
            coordinator.MarkParticleAnimationLoopStopped();
        }
    }

    internal void ClearUiAndParticlePreviewState()
    {
        StopParticleAnimationLoop();
        _uiCanvasIsPanning = _particleIsOrbiting = _particleIsPanning = false;
        _uiAndParticlePreviewCoordinator?.ClearAllState();
        UiCanvasPreviewCanvas?.InvalidateVisual();
        ParticlePreviewCanvas?.InvalidateVisual();
    }

    private void HideStandardPreviewSurfacesForInteractivePanel()
    {
        TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null) ImagePreviewBox.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
    }

    private void RenderUiCanvasPreviewFrame() { if (CanRenderUiCanvasPreview()) UiCanvasPreviewCanvas?.InvalidateVisual(); }
    private void RenderParticlePreviewFrame() { if (CanRenderParticlePreview()) ParticlePreviewCanvas?.InvalidateVisual(); }

    private void UiCanvasPreviewViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.UiCanvasPreview.IsActive || UiCanvasPreviewViewport == null) return;
        var pos = e.GetPosition(UiCanvasPreviewViewport); var props = e.GetCurrentPoint(UiCanvasPreviewViewport).Properties;
        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed) { _uiCanvasIsPanning = true; _uiCanvasLastPointerPoint = pos; e.Pointer.Capture(UiCanvasPreviewViewport); e.Handled = true; }
        else if (props.IsLeftButtonPressed) { var hitPos = UiCanvasPreviewCanvas != null ? e.GetPosition(UiCanvasPreviewCanvas) : pos; ViewModel.UiCanvasPreview.SelectAtViewportPoint((float)hitPos.X, (float)hitPos.Y); e.Handled = true; }
    }

    private void UiCanvasPreviewViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_uiCanvasIsPanning || !ViewModel.UiCanvasPreview.IsActive || UiCanvasPreviewViewport == null) return;
        var pos = e.GetPosition(UiCanvasPreviewViewport);
        ViewModel.UiCanvasPreview.ApplyPanDelta((float)(pos.X - _uiCanvasLastPointerPoint.X), (float)(pos.Y - _uiCanvasLastPointerPoint.Y));
        _uiCanvasLastPointerPoint = pos; e.Handled = true;
    }

    private void UiCanvasPreviewViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!ViewModel.UiCanvasPreview.IsActive || UiCanvasPreviewViewport == null) return;
        var pos = UiCanvasPreviewCanvas != null ? e.GetPosition(UiCanvasPreviewCanvas) : e.GetPosition(UiCanvasPreviewViewport);
        var bounds = UiCanvasPreviewCanvas?.Bounds ?? UiCanvasPreviewViewport.Bounds;
        GetUiParticleCoordinator().ApplyUiCanvasWheelZoom(e.Delta.Y, (float)pos.X, (float)pos.Y, (float)bounds.Width, (float)bounds.Height);
        e.Handled = true;
    }

    private void ParticlePreviewViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.ParticleSystemPreview.IsActive || ParticlePreviewViewport == null) return;
        var props = e.GetCurrentPoint(ParticlePreviewViewport).Properties;
        if (!props.IsLeftButtonPressed && !props.IsRightButtonPressed && !props.IsMiddleButtonPressed) return;
        _particleIsOrbiting = props.IsLeftButtonPressed; _particleIsPanning = !props.IsLeftButtonPressed;
        _particleLastPointerPoint = e.GetPosition(ParticlePreviewViewport); e.Pointer.Capture(ParticlePreviewViewport); e.Handled = true;
    }

    private void ParticlePreviewViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if ((!_particleIsOrbiting && !_particleIsPanning) || !ViewModel.ParticleSystemPreview.IsActive || ParticlePreviewViewport == null) return;
        var pos = e.GetPosition(ParticlePreviewViewport);
        float dx = (float)(pos.X - _particleLastPointerPoint.X), dy = (float)(pos.Y - _particleLastPointerPoint.Y);
        _particleLastPointerPoint = pos;
        if (_particleIsOrbiting) ViewModel.ParticleSystemPreview.OrbitDelta(dx, dy); else ViewModel.ParticleSystemPreview.PanDelta(dx, dy);
        e.Handled = true;
    }

    internal async Task PreviewSceneHierarchyNodeUiAsync(GameObjectNode? selectedNode)
    {
        var capturedToken = CaptureCurrentExecutionToken();
        var coordinator = GetUiParticleCoordinator();
        var prepared = await coordinator.PrepareSceneHierarchyUiPreviewAsync(selectedNode, SceneTreeView?.SelectedItem as GameObjectNode);
        if (prepared == null) return;
        bool committed = false;
        try
        {
            if (IsWindowClosingOrClosed || !IsExecutionTokenCurrentForActiveContext(capturedToken))
            {
                return;
            }
            PrepareScenePreviewTabSwitch();
            CancelPendingPreview(); CloseAllDockedEditors(restoreLivePreview: false); ClearScene3DAndLive2DPreviewState();
            VideoReset(); AudioReset(); Stop2DAnimation(); HideAnimationPlayback(); ClearTextAssetPreview();
            PreviewSession.ClearGameObjectInspector(); PreviewSession.ClearMonoBehaviourTree(); ClearPreviewOverlaysAndControls(); ClearCurrentPreviewAssetPins();
            ActivateInteractivePreviewSurface(PreviewSurfaceKind.UiCanvas, null);
            coordinator.CommitSceneHierarchyUiPreview(prepared);
            committed = true;
            TryApplyPendingWorkspaceTabPostLoadState();
        }
        finally
        {
            if (!committed)
            {
                prepared.Document.Dispose();
            }
        }
    }

    internal async Task PreviewSceneHierarchyNodeParticlesAsync(GameObjectNode? selectedNode)
    {
        var capturedToken = CaptureCurrentExecutionToken();
        var coordinator = GetUiParticleCoordinator();
        var prepared = await coordinator.PrepareSceneHierarchyParticlePreviewAsync(selectedNode, SceneTreeView?.SelectedItem as GameObjectNode);
        if (prepared == null) return;
        bool committed = false;
        try
        {
            if (IsWindowClosingOrClosed || !IsExecutionTokenCurrentForActiveContext(capturedToken))
            {
                return;
            }
            PrepareScenePreviewTabSwitch();
            CancelPendingPreview(); CloseAllDockedEditors(restoreLivePreview: false); ClearScene3DAndLive2DPreviewState();
            VideoReset(); AudioReset(); Stop2DAnimation(); HideAnimationPlayback(); ClearTextAssetPreview();
            PreviewSession.ClearGameObjectInspector(); PreviewSession.ClearMonoBehaviourTree(); ClearPreviewOverlaysAndControls(); ClearCurrentPreviewAssetPins();
            ActivateInteractivePreviewSurface(PreviewSurfaceKind.ParticleSystem, null);
            coordinator.CommitSceneHierarchyParticlePreview(prepared);
            committed = true;
            TryApplyPendingWorkspaceTabPostLoadState();
        }
        finally
        {
            if (!committed)
            {
                prepared.Document.Dispose();
            }
        }
    }

    private async Task<bool> TryOpenUiOrParticlePreviewForNonMeshGameObjectBackgroundAsync(
        AssetItem assetItem, GameObject rootGo, long requestId, long previewVersion, CancellationToken token)
    {
        var capturedToken = CaptureCurrentExecutionToken();
        var coordinator = GetUiParticleCoordinator();
        var prepared = await coordinator.TryPrepareNonMeshPreviewAsync(rootGo, token).ConfigureAwait(false);

        if (prepared.ParticleDocument != null)
        {
            var particleDocument = prepared.ParticleDocument;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsWindowClosingOrClosed
                    || !IsPreviewRequestCurrent(requestId, previewVersion, token)
                    || !IsExecutionTokenCurrentForActiveContext(capturedToken))
                {
                    particleDocument.Dispose();
                    return;
                }

                var committed = false;
                try
                {
                    _2dAnimWasPlayingBeforeTabSwitch = false; CancelPendingPreview(); CloseAllDockedEditors(restoreLivePreview: false); ClearScene3DAndLive2DPreviewState();
                    VideoReset(); AudioReset(); ResetNonMeshPreviewOverlays(); ClearCurrentPreviewAssetPins();
                    ActivateInteractivePreviewSurface(PreviewSurfaceKind.ParticleSystem, assetItem);
                    coordinator.CommitNonMeshParticlePreview(prepared.ParticleRoot!, particleDocument, assetItem.Name);
                    committed = true;
                    StartParticleAnimationLoop();
                    TryApplyPendingWorkspaceTabPostLoadState();
                }
                finally
                {
                    if (!committed)
                    {
                        particleDocument.Dispose();
                    }
                }
            });
            return true;
        }

        if (prepared.UiDocument != null)
        {
            var uiDocument = prepared.UiDocument;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsWindowClosingOrClosed
                    || !IsPreviewRequestCurrent(requestId, previewVersion, token)
                    || !IsExecutionTokenCurrentForActiveContext(capturedToken))
                {
                    uiDocument.Dispose();
                    return;
                }

                var committed = false;
                try
                {
                    _2dAnimWasPlayingBeforeTabSwitch = false; CancelPendingPreview(); CloseAllDockedEditors(restoreLivePreview: false); ClearScene3DAndLive2DPreviewState();
                    VideoReset(); AudioReset(); ResetNonMeshPreviewOverlays(); ClearCurrentPreviewAssetPins();
                    ActivateInteractivePreviewSurface(PreviewSurfaceKind.UiCanvas, assetItem);
                    coordinator.CommitNonMeshUiPreview(prepared.UiRoot!, uiDocument, assetItem.Name);
                    committed = true;
                    TryApplyPendingWorkspaceTabPostLoadState();
                }
                finally
                {
                    if (!committed)
                    {
                        uiDocument.Dispose();
                    }
                }
            });
            return true;
        }

        return false;
    }

    private void PrepareScenePreviewTabSwitch()
    {
        _lastPreviewedAssetUniqueId = null; _2dAnimWasPlayingBeforeTabSwitch = false;
        if (RightTabControl != null && RightTabControl.SelectedIndex != 0) { _suppressNextRightTabSelectionPreview = true; RightTabControl.SelectedIndex = 0; }
        PreviewSession.ActiveRightTab = RightPanelTab.Preview;
    }

    private void ResetNonMeshPreviewOverlays()
    {
        Stop2DAnimation(); HideAnimationPlayback(); ClearTextAssetPreview();
        PreviewSession.ClearMonoBehaviourTree(); PreviewSession.ClearGameObjectInspector(); ClearPreviewOverlaysAndControls();
    }

    private void ActivateInteractivePreviewSurface(PreviewSurfaceKind surfaceKind, AssetItem? assetItem)
    {
        GLPreviewControl?.StopAnimation(); PreviewSession.ActivateSurface(surfaceKind, assetItem, isLoading: false); HideStandardPreviewSurfacesForInteractivePanel();
    }
}
